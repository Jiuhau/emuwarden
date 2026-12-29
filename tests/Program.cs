using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using EmuWarden;

string sandbox = Path.Combine(Path.GetTempPath(), "emuwarden-v2-tests-" + Guid.NewGuid().ToString("N"));
string dataDir = Path.Combine(sandbox, "data");   // 往里一层：设备锁默认在数据目录旁边
Environment.SetEnvironmentVariable("EMUWARDEN_DATA_DIR", dataDir);
Environment.SetEnvironmentVariable("EMUWARDEN_SANDBOX", sandbox);   // 要写、要运行的都得在这里面

int passed = 0, failed = 0;

void Assert(bool cond, string msg)
{
    if (!cond) throw new Exception(msg);
}

// 分片并行跑：--shard 1/4 只跑第 1 份（共 4 份）；--only 文字 只跑名字里含这段文字的
int ArgAt(string name) => Array.IndexOf(args, name) is >= 0 and var at && at + 1 < args.Length ? at + 1 : -1;
string only = ArgAt("--only") is > 0 and var o ? args[o] : "";
int[] shard = ArgAt("--shard") is > 0 and var sh ? args[sh].Split('/').Select(int.Parse).ToArray() : [1, 1];
int seen = 0;

void RunTest(string name, Action body)
{
    if (seen++ % shard[1] != shard[0] - 1 || !name.Contains(only)) return;
    var watch = System.Diagnostics.Stopwatch.StartNew();
    try
    {
        body();
        passed++;
        Console.WriteLine($"[PASS] {name}（{watch.Elapsed.TotalSeconds:0.0} 秒）");
    }
    catch (Exception ex)
    {
        failed++;
        Console.WriteLine($"[FAIL] {name}: {ex.Message}");
    }
}

ClientIdentity MakeId(ActorKind kind, string key, string pane, int pid, string label = null) => new()
{
    Kind = kind,
    ActorKey = key,
    DisplayName = label ?? kind.ToString(),
    Pane = pane,
    OwnerStamp = new ProcessStamp(pid, 1000 + pid),
    AiClientStamp = new ProcessStamp(pid, 1000 + pid),
};

TargetResolver.EmuWindow MakeWin(string kind, int idx, string name, int pid) => new()
{
    Kind = kind,
    Index = idx,
    Name = name,
    Hwnd = (IntPtr)(0x2000 + idx),
    Pid = pid,
    Proc = kind == "ld" ? "dnplayer.exe" : "MuMuNxDevice.exe",
};

DeviceManager MakeMgr(List<TargetResolver.EmuWindow> wins, Func<DateTime> clock, out List<string> closed, out List<(string Pane, string Msg)> notices)
{
    var closedList = new List<string>();
    var noticeList = new List<(string, string)>();
    closed = closedList;
    notices = noticeList;
    var cfg = new EmuConfig { EnableGateway = false, AutoClose = true, IdleCloseSeconds = 300, CountdownShowSeconds = 60, HumanPauseSeconds = 30, PreemptionWaitSeconds = 30 };
    var mgr = new DeviceManager(cfg, new TargetResolver())
    {
        Now = clock,
        WindowsOverride = () => wins,
        ProcessesOverride = () => new(),
        LockDevice = _ => new DummyLock(),
        StampOf = pid => new ProcessStamp(pid, 1000 + pid),
        PowerStopHandler = (k, _, _) => { closedList.Add(k); return null; },
        PowerStartHandler = (k, _) => null,
        NotifyPaneHandler = (p, m, _) => { noticeList.Add((p, m)); return true; },
    };
    return mgr;
}

// sync 通道的一帧：4 字节动词 + 4 字节小端长度 + 路径
void WriteSyncFrame(NetworkStream ns, string verb, string path)
{
    var p = Encoding.UTF8.GetBytes(path);
    var frame = new byte[8 + p.Length];
    Encoding.ASCII.GetBytes(verb).CopyTo(frame, 0);
    BitConverter.TryWriteBytes(frame.AsSpan(4, 4), (uint)p.Length);
    p.CopyTo(frame, 8);
    ns.Write(frame);
    ns.Flush();
}

// sync 通道的回包是 8 字节帧头（DONE/OKAY/FAIL + 长度），整帧读掉，别把后 4 字节留给下一帧
string ReadSyncStatus(NetworkStream ns)
{
    var b = new byte[8];
    return AdbProtocol.ReadExactAsync(ns, b, 0, 8, CancellationToken.None).GetAwaiter().GetResult()
        ? Encoding.ASCII.GetString(b, 0, 4)
        : "(连接断开)";
}

NetworkStream OpenSync(TcpClient client, int gwPort)
{
    client.Connect(IPAddress.Loopback, gwPort);
    var ns = client.GetStream();
    AdbProtocol.WritePacketAsync(ns, "host:transport-any", CancellationToken.None).GetAwaiter().GetResult();
    Assert(AdbProtocol.ReadStatusAsync(ns, CancellationToken.None).GetAwaiter().GetResult() == "OKAY", "transport-any ok");
    AdbProtocol.WritePacketAsync(ns, "sync:", CancellationToken.None).GetAwaiter().GetResult();
    Assert(AdbProtocol.ReadStatusAsync(ns, CancellationToken.None).GetAwaiter().GetResult() == "OKAY", "sync ok");
    return ns;
}

RunTest("托盘确认：文案与默认取消", () =>
{
    var state = new DeviceState { DeviceKey = "ld:0", DisplayName = "雷电" };
    var snapshot = new DeviceSnapshot { State = state };
    void Check(bool shutdown, string expected)
    {
        var page = TrayApp.Confirmation(snapshot, shutdown);
        string action = shutdown ? "关机" : "强制释放";
        Assert(page.Heading == action && page.Buttons[0].Text == action, "动作");
        Assert(page.AllowCancel && page.DefaultButton == page.Buttons[1] && page.DefaultButton.Text == "取消", "取消");
        Assert(page.Text == "雷电 (ld:0)\n" + expected, page.Text);
    }
    Check(false, "当前无人使用。");
    state.HumanHold = true;
    Check(false, "正在使用：你\n将解除持续接管。");
    state.HumanHold = false;
    snapshot = new DeviceSnapshot { State = state, HumanPauseSeconds = 30 };
    Check(false, "正在使用：你\n将解除人工暂停。");
    snapshot = new DeviceSnapshot { State = state };
    Check(true, "将关闭这台模拟器。");
    state.Foreground = new ForegroundHolder { Label = "更新" };
    Check(false, "正在使用：更新\n将中断正在使用这台模拟器的任务。");
    snapshot.LiveReaders.Add(new ReaderActivity { Identity = MakeId(ActorKind.Script, "a", null, 1, "读屏") });
    Check(false, "正在使用：更新、读屏\n将中断正在使用这台模拟器的任务。");
    Check(true, "正在使用：更新、读屏\n将关闭这台模拟器。正在使用的任务将中断。");
    state.HumanHold = true;
    Check(false, "正在使用：你、更新、读屏\n将中断正在使用这台模拟器的任务。将解除持续接管。");
    Check(true, "正在使用：你、更新、读屏\n将关闭这台模拟器。正在使用的任务将中断。");
});

RunTest("托盘确认：取消、确认、状态变化与设备消失", () =>
{
    foreach (bool shutdown in new[] { false, true })
    {
        var wins = new List<TargetResolver.EmuWindow> { MakeWin("ld", 0, "雷电", 11) };
        var mgr = MakeMgr(wins, () => DateTime.Now, out var closed, out _);
        const string key = "ld:0";
        var state = mgr.SnapshotForUi().Single().State;
        if (!shutdown)
        {
            state.HumanLastInputAt = DateTime.Now;
            TrayApp.ConfirmAndRun(mgr, key, shutdown, _ => true);
            Assert(state.HumanLastInputAt == null, "解除人工暂停");
        }
        state.HumanHold = true;
        TrayApp.ConfirmAndRun(mgr, key, shutdown, _ => false);
        Assert(state.HumanHold && closed.Count == 0, "取消");
        state.HumanHold = false;
        TrayApp.ConfirmAndRun(mgr, key, shutdown, _ =>
        {
            state.HumanHold = true;
            return true;
        });
        Assert(shutdown ? closed.Count == 1 : !state.HumanHold, "按最新状态执行");
        closed.Clear();
        state.HumanHold = true;
        TrayApp.ConfirmAndRun(mgr, key, shutdown, _ =>
        {
            wins.Clear();
            return true;
        });
        Assert(state.HumanHold && closed.Count == 0, "设备消失");
    }
});

RunTest("分设备锁与计划任务的全局维护锁互斥", DeviceRangeLockChecks.Run);
RunTest("重连 adb：手动开机、重启与管家开机就绪", UpstreamReconnectChecks.PowerEvents);
RunTest("重连 adb：转发查表、重试和保留临时目标", UpstreamReconnectChecks.PreserveMappings);
RunTest("重连 adb：取消与沙盒隔离", UpstreamReconnectChecks.CancelAndIsolate);
RunTest("重连 adb：只连开着的雷电和 MuMu，端口按现有算法和 mumu-cli", UpstreamReconnectChecks.OnlyRunning);
RunTest("重连 adb：第一次连不上，隔一会儿连上即停", UpstreamReconnectChecks.RetryThenConnect);
RunTest("重连 adb：一直连不上，试满次数停下", UpstreamReconnectChecks.GiveUp);
RunTest("重连 adb：管家启动不阻塞，上游服务被重启后再连一次", UpstreamReconnectChecks.UpstreamRestart);

RunTest("AdbProtocol 读写分类：内存读取/过滤管道放行，输入/安装/写重定向/kill拦截", () =>
{
    var r1 = AdbProtocol.Classify("shell:dd if=/proc/4231/mem bs=4096 skip=1 count=1 2>/dev/null");
    Assert(r1.Access == AccessClass.ReadOnly && r1.ActionLabel == "读内存中", $"mem read: {r1}");

    var r2 = AdbProtocol.Classify("shell:dumpsys activity activities | grep mResumedActivity");
    Assert(r2.Access == AccessClass.ReadOnly, $"dumpsys pipe: {r2}");

    var r3 = AdbProtocol.Classify("shell:logcat -d -t 50 | tail -n 20");
    Assert(r3.Access == AccessClass.ReadOnly && r3.ActionLabel == "读日志", $"logcat pipe: {r3}");

    var r4 = AdbProtocol.Classify("framebuffer:");
    Assert(r4.Access == AccessClass.ReadOnly, $"framebuffer: {r4}");

    var r5 = AdbProtocol.Classify("shell:su -c 'cat /proc/1234/maps | grep libil2cpp'");
    Assert(r5.Access == AccessClass.ReadOnly && r5.ActionLabel == "读内存中", $"su cat maps: {r5}");

    Assert(AdbProtocol.ClassifySyncVerb("RECV").Access == AccessClass.ReadOnly, "sync RECV");
    Assert(AdbProtocol.ClassifySyncVerb("STAT").Access == AccessClass.ReadOnly, "sync STAT");
    Assert(AdbProtocol.ClassifySyncVerb("SEND").Access == AccessClass.ForegroundWrite, "sync SEND");
    Assert(AdbProtocol.ClassifySyncVerb("LIS2").Access == AccessClass.ReadOnly, "sync LIS2（v2 列目录）");
    Assert(AdbProtocol.ClassifySyncVerb("SND2").Access == AccessClass.ForegroundWrite, "sync SND2（v2 推送）");
    Assert(AdbProtocol.ClassifySyncVerb("XXXX").Access == AccessClass.ForegroundWrite, "不认识的 sync 动词按写入从严");
    Assert(AdbProtocol.SyncVerbHasPath("SEND") && !AdbProtocol.SyncVerbHasPath("DONE"), "命令帧带路径负载，DONE 不带");

    foreach (var w in new[]
    {
        "shell:input tap 100 200",
        "shell:am force-stop com.example.game",
        "shell:pm install -r /sdcard/a.apk",
        "shell:cat /sdcard/a > /sdcard/b",
        "shell:getprop; input tap 1 2",
        "shell:logcat -c",
        "shell:wm size 720x1280",
        "root:",
        "reboot:",
    })
    {
        var cw = AdbProtocol.Classify(w);
        Assert(cw.Access == AccessClass.ForegroundWrite, $"expected write for {w}, got {cw}");
    }
});

RunTest("拉日志是后台只读：adb logcat 的真实写法、su 读文件放行；清日志、改缓冲区、写设备文件仍按写入", () =>
{
    // 前缀和引号是 adb 41 实际发出来的原文
    const string adb = "shell,v2,TERM=xterm-256color:export ANDROID_LOG_TAGS=\"''\"; exec logcat";
    foreach (var s in new[]
    {
        adb,
        adb + " '-d' '-t' '3' 'ActivityManager:I' '*:S'",
        adb + " '-v' 'color' '-b' 'crash' '--pid=123'",
        adb + " '-T' '12-23 21:00:00.000' '-e' 'foo|bar'",
        "shell:export ANDROID_LOG_TAGS=\"*:W\"; exec logcat '-d'",
        "shell:logcat -d -s Unity",
        "shell:logcat -g",
        "exec:su -c 'cat /data/data/com.example/files/current.glog'",
        "exec:su 0 sh -c 'head -c 100 /data/data/com.example/files/current.glog'",
    })
    {
        var c = AdbProtocol.Classify(s);
        Assert(c.Access == AccessClass.ReadOnly, $"应只读：{s}，得到 {c}");
    }
    Assert(AdbProtocol.Classify(adb + " '-d'").ActionLabel == "读日志", "标签");
    foreach (var s in new[]
    {
        adb + " '-c'", adb + " '--clear'", adb + " '-b' 'all' '-c'", adb + " '-dc'", adb + " '-G' '16M'", adb + " '-G16M'",
        adb + " '--buffer-size=16M'", adb + " '-P' ''", adb + " '-f' '/sdcard/a.txt'",
        "shell:logcat -G 16M", "shell:logcat --clear", "shell:logcat -d -f /sdcard/a.txt",
        "shell:export ANDROID_LOG_TAGS=\"$(input tap 1 2)\"; exec logcat '-d'",
        "shell:export ANDROID_LOG_TAGS=\"\"; exec logcat '-d'; input tap 1 2",
        "shell:export ANDROID_LOG_TAGS=\"\"; exec input tap 1 2",
        "shell:export ANDROID_LOG_TAGS=\"\"; exec logcatx",
        "shell:su 0 sh -c 'input tap 1 2'", "shell:su 0 sh -c 'cat /a > /b'",
    })
    {
        var c = AdbProtocol.Classify(s);
        Assert(c.Access == AccessClass.ForegroundWrite, $"应写入：{s}，得到 {c}");
    }
});

ShellClassifyChecks.Run(RunTest);
LockAuditChecks.Run(RunTest);
BootChecks.Run(RunTest);
StuckCommandChecks.Run(RunTest);
MuMuLeftoverChecks.Run(RunTest);
MemoryWarnChecks.Run(RunTest);

RunTest("玩法2 混合无感门禁：空闲自动占位，别的窗口拦截报持有者，只读并行放行", () =>
{
    var now = new DateTime(2026, 12, 18, 13, 0, 0);
    var ld0 = MakeWin("ld", 0, "雷电 0", 40001);
    var mgr = MakeMgr(new() { ld0 }, () => now, out _, out _);

    HerdrNames.Override = p => p switch { "w1:p1" => "Claude·测试A", "w1:p2" => "Codex·测试B", _ => null };
    try
    {
        var a = MakeId(ActorKind.Claude, "claude:pane:w1:p1", "w1:p1", 1001);
        var b = MakeId(ActorKind.Codex, "codex:pane:w1:p2", "w1:p2", 1002);

        // 1. A 敲写入：空闲直接无感占位放行
        var authA = mgr.AuthorizeAdb(a, "ld:0", AccessClass.ForegroundWrite, "操作屏幕");
        Assert(authA.Allowed, "idle write should auto-acquire");

        // 2. B 敲写入：被 A 占着直接拦截，且报告持有者窗口名
        now = now.AddMinutes(2);
        var authB = mgr.AuthorizeAdb(b, "ld:0", AccessClass.ForegroundWrite, "安装应用");
        Assert(!authB.Allowed && authB.RejectReason.Contains("Claude·测试A") && authB.RejectReason.Contains("2 分钟"), authB.RejectReason);

        // 3. B 敲只读（读内存）：永远并行放行，不抢前台
        var readB = mgr.AuthorizeAdb(b, "ld:0", AccessClass.ReadOnly, "读内存中");
        Assert(readB.Allowed, "readonly should bypass foreground lock");
        mgr.EndAdbCall("ld:0", AccessClass.ReadOnly, readB.LeaseToken, "读内存中");

        // 4. A 释放后 B 即可自动占位
        mgr.EndAdbCall("ld:0", AccessClass.ForegroundWrite, authA.LeaseToken, "操作屏幕");
        mgr.Release("ld:0", null, a, close: false);
        var authB2 = mgr.AuthorizeAdb(b, "ld:0", AccessClass.ForegroundWrite, "安装应用");
        Assert(authB2.Allowed, "after release, B should acquire");
    }
    finally { HerdrNames.Override = null; }
});

RunTest("高优游戏更新：同窗手动触发平滑接管（根治自让行），异窗温和通知并允许 30 秒后强抢", () =>
{
    var now = new DateTime(2026, 12, 18, 13, 10, 0);
    var ld1 = MakeWin("ld", 1, "雷电 1", 40002);
    var mgr = MakeMgr(new() { ld1 }, () => now, out _, out var notices);
    HerdrNames.Override = p => p switch { "w1:pA" => "Claude·自动更新", "w1:pB" => "Codex·刷图", _ => null };
    try
    {
        var aiWinA = MakeId(ActorKind.Claude, "claude:pane:w1:pA", "w1:pA", 2001);
        var updaterFromA = MakeId(ActorKind.Script, "claude:pane:w1:pA", "w1:pA", 2002, "游戏更新脚本");
        // 同窗先敲了一次写入（如 adb root）产生隐式占位
        var authA = mgr.AuthorizeAdb(aiWinA, "ld:1", AccessClass.ForegroundWrite, "切换 root");
        Assert(authA.Allowed, "implicit acquire");
        mgr.EndAdbCall("ld:1", AccessClass.ForegroundWrite, authA.LeaseToken, "切换 root");
        // 同窗启动的高优更新任务直接平滑接管，不等 30 秒也不发通知
        var acqSelf = mgr.Acquire("ld:1", updaterFromA, "游戏自动更新", "upd1", "update", false, 0);
        Assert((bool)acqSelf.GetType().GetProperty("ok")!.GetValue(acqSelf)!, "same-pane update should smoothly take over");
        Assert(notices.Count == 0, "no notification needed for same-pane self takeover");

        // 释放后换成 B 窗口在占着，此时 A 发起高优更新 -> 先温和拦截通知
        mgr.Release("ld:1", null, updaterFromA, false);
        var aiWinB = MakeId(ActorKind.Codex, "codex:pane:w1:pB", "w1:pB", 2003);
        var authB = mgr.AuthorizeAdb(aiWinB, "ld:1", AccessClass.ForegroundWrite, "操作屏幕");
        Assert(authB.Allowed, "B acquires");
        mgr.EndAdbCall("ld:1", AccessClass.ForegroundWrite, authB.LeaseToken, "操作屏幕");

        // 在后台线程调用 Acquire(update, wait=35)，先触发通知并阻塞，随后把时钟推进 31 秒放行强抢
        object asyncRes = null;
        var t = Task.Run(() => { asyncRes = mgr.Acquire("ld:1", updaterFromA, "游戏自动更新", "upd2", "update", false, 35); });
        for (int i = 0; i < 40 && notices.Count == 0; i++) Thread.Sleep(50);
        Assert(notices.Count == 1 && notices[0].Pane == "w1:pB", "should notify B window");
        // 在让行期内 B 发写入会被拦截
        var bBlocked = mgr.AuthorizeAdb(aiWinB, "ld:1", AccessClass.ForegroundWrite, "操作屏幕");
        Assert(!bBlocked.Allowed && bBlocked.RejectReason.Contains("游戏更新"), bBlocked.RejectReason);

        now = now.AddSeconds(31);
        Assert(t.Wait(5000), "Acquire(update) did not complete within 5s after advancing clock");
        Assert((bool)asyncRes.GetType().GetProperty("ok")!.GetValue(asyncRes)!, "update should preempt after 30s");
    }
    finally { HerdrNames.Override = null; }
});

RunTest("App 工具：实际 shell v2 命令在他人占用和人工接管时只允许读取", () =>
{
    var mgr = MakeMgr(new() { MakeWin("ld", 0, "雷电 0", 41001) }, () => DateTime.Now, out _, out _);
    var owner = MakeId(ActorKind.Claude, "owner", "w1:p1", 1001);
    var other = MakeId(ActorKind.Codex, "other", "w1:p2", 1002);
    Assert(mgr.AuthorizeAdb(owner, "ld:0", AccessClass.ForegroundWrite, "操作屏幕").Allowed, "未占位");
    foreach (var actor in new[] { other, owner })
    {
        if (actor == owner) Assert(mgr.ToggleHumanHold("ld:0"), "接管失败");
        foreach (var (cmd, allowed) in new (string, bool)[] {
            ("pm list packages -3", true), ("dumpsys activity activities", true), ("cmd clipboard get", true),
            ("uiautomator dump /data/local/tmp/a.xml >/dev/null 2>&1; cat /data/local/tmp/a.xml; rm -f /data/local/tmp/a.xml", true),
            ("cmd clipboard set 'hello'", false), ("pm clear com.app", false), ("pm uninstall com.app", false),
            ("pm install -r -S 100 -", false), ("am force-stop com.app", false),
            ("am start -a android.intent.action.MAIN -c android.intent.category.LAUNCHER -p com.app", false)
        })
        {
            var service = "shell,v2,raw:" + cmd;
            var (access, label) = AdbProtocol.Classify(service);
            var auth = mgr.AuthorizeAdb(actor, "ld:0", access, label, service);
            Assert(auth.Allowed == allowed && (allowed || !string.IsNullOrEmpty(auth.RejectReason)), cmd);
            if (allowed) mgr.EndAdbCall("ld:0", access, auth.LeaseToken, label);
        }
    }
});

RunTest("人工判定：仅画面内点击暂停 30 秒，挪窗口不算；持续接管锁定直至还给 AI", () =>
{
    var now = new DateTime(2026, 12, 18, 13, 20, 0);
    var ld2 = MakeWin("ld", 2, "雷电 2", 40003);
    var mgr = MakeMgr(new() { ld2 }, () => now, out _, out _);
    mgr.WindowsOverride = () => new() { ld2 };
    // 模拟非画面区（例如标题栏/挪窗口）返回 false
    mgr.InScreenArea = (_, _, pt) => pt.Y >= 40;

    var ai = MakeId(ActorKind.Claude, "claude:pane:w1:p3", "w1:p3", 3001);
    Assert(mgr.AuthorizeAdb(ai, "ld:2", AccessClass.ForegroundWrite, "操作屏幕").Allowed, "ai holds");

    // 挪窗口（y=10）不算人工，需绕过 WindowOf 的真实 HWND 校验，用状态验证 ToggleHumanHold + InScreenArea 逻辑
    Assert(!mgr.InScreenArea(ld2.Hwnd, (IntPtr)1, new Native.POINT(100, 10)), "title bar must be false");
    Assert(mgr.InScreenArea(ld2.Hwnd, (IntPtr)1, new Native.POINT(100, 200)), "render area must be true");

    // 点气泡「持续接管」
    Assert(mgr.ToggleHumanHold("ld:2"), "toggle human hold on");
    var blocked = mgr.AuthorizeAdb(ai, "ld:2", AccessClass.ForegroundWrite, "操作屏幕");
    Assert(!blocked.Allowed && blocked.RejectReason.Contains("持续接管"), blocked.RejectReason);
    // 后台只读在持续接管期间仍允许并行
    Assert(mgr.AuthorizeAdb(ai, "ld:2", AccessClass.ReadOnly, "读内存中").Allowed, "readonly allowed under human hold");

    // 点「还给 AI」后恢复
    Assert(!mgr.ToggleHumanHold("ld:2"), "toggle human hold off");
    Assert(mgr.AuthorizeAdb(ai, "ld:2", AccessClass.ForegroundWrite, "操作屏幕").Allowed, "ai resumes after release");
});

RunTest("AI 申请使用：人工操作期间弹申请，同意立刻放行，拒绝/没人理都继续等且有冷却", () =>
{
    var now = new DateTime(2026, 12, 19, 14, 0, 0);
    var ld7 = MakeWin("ld", 7, "雷电 7", 40008);
    var mgr = MakeMgr(new() { ld7 }, () => now, out _, out var notices);
    mgr.WindowOfOverride = _ => ld7;
    mgr.InScreenArea = (_, _, _) => true;
    var pt = new Native.POINT(100, 200);
    var ai = MakeId(ActorKind.Codex, "codex:pane:w9:p1", "w9:p1", 3101);
    DeviceSnapshot Snap() => mgr.SnapshotForUi().First(s => s.State.DeviceKey == "ld:7");

    // 1. 用户在画面里动了手，AI 要用前台 -> 被挡，同时在气泡上弹申请
    mgr.OnHumanInput(ld7.Hwnd, pt, false);
    var r1 = mgr.AuthorizeAdb(ai, "ld:7", AccessClass.ForegroundWrite, "点屏幕");
    Assert(!r1.Allowed && r1.RejectReason.Contains("AI 申请使用"), r1.RejectReason);
    Assert(Snap().ConsentSeconds > 0 && Snap().State.Consent != null, "气泡上应有待回应的申请");

    // 2. 点「同意」：人工暂停立刻解除，AI 放行；结果由挂着的命令自己返回，不另发通知
    Assert(mgr.GrantHumanConsent("ld:7"), "grant");
    var ok = mgr.AuthorizeAdb(ai, "ld:7", AccessClass.ForegroundWrite, "点屏幕");
    Assert(ok.Allowed, "同意之后 AI 应立刻能用：" + ok.RejectReason);
    mgr.EndAdbCall("ld:7", AccessClass.ForegroundWrite, ok.LeaseToken, "点屏幕");
    Thread.Sleep(100);
    Assert(notices.Count == 0, "同意后不发通知");

    // 3. 用户又动手 -> 重新暂停，AI 必须重新申请
    now = now.AddSeconds(5);
    mgr.OnHumanInput(ld7.Hwnd, pt, false);
    var r2 = mgr.AuthorizeAdb(ai, "ld:7", AccessClass.ForegroundWrite, "点屏幕");
    Assert(!r2.Allowed && r2.RejectReason.Contains("AI 申请使用"), r2.RejectReason);

    // 3b. 设备已被别的窗口占着的 AI 来敲门：同意也轮不到它，不拿它的申请打扰用户
    var other = MakeId(ActorKind.Claude, "claude:pane:w9:p2", "w9:p2", 3102);
    var rOther = mgr.AuthorizeAdb(other, "ld:7", AccessClass.ForegroundWrite, "点屏幕");
    Assert(!rOther.Allowed && !rOther.RejectReason.Contains("申请"), "不该替占不到的 AI 申请：" + rOther.RejectReason);

    // 4. 点「拒绝」：继续暂停，冷却期内不再弹
    Assert(mgr.DenyHumanConsent("ld:7"), "deny");
    var r3 = mgr.AuthorizeAdb(ai, "ld:7", AccessClass.ForegroundWrite, "点屏幕");
    Assert(!r3.Allowed && !r3.RejectReason.Contains("申请"), "拒绝后不该再弹：" + r3.RejectReason);
    Assert(Snap().State.Consent == null, "冷却期内不该有申请");

    // 5. 冷却过后、用户还在操作：可以再弹一次；10 秒没人理就自动收掉，按原逻辑继续等
    now = now.AddSeconds(200);
    mgr.OnHumanInput(ld7.Hwnd, pt, false);
    var r4 = mgr.AuthorizeAdb(ai, "ld:7", AccessClass.ForegroundWrite, "点屏幕");
    Assert(!r4.Allowed && r4.RejectReason.Contains("AI 申请使用"), r4.RejectReason);
    now = now.AddSeconds(11);
    Assert(Snap().State.Consent == null && Snap().ConsentSeconds == 0, "没人理的申请要自动收掉");
    var r5 = mgr.AuthorizeAdb(ai, "ld:7", AccessClass.ForegroundWrite, "点屏幕");
    Assert(!r5.Allowed && !r5.RejectReason.Contains("申请"), "没人理之后继续等，不再连弹：" + r5.RejectReason);

    // 6. 用户 30 秒不动，人工暂停自然结束，AI 照旧自动恢复
    now = now.AddSeconds(31);
    var r6 = mgr.AuthorizeAdb(ai, "ld:7", AccessClass.ForegroundWrite, "点屏幕");
    Assert(r6.Allowed, "人工暂停结束后 AI 应自动恢复：" + r6.RejectReason);
    mgr.EndAdbCall("ld:7", AccessClass.ForegroundWrite, r6.LeaseToken, "点屏幕");
});

RunTest("5 分钟空闲自动关机：有后台只读或取消按钮时不关，纯空闲满 5 分钟自动关", () =>
{
    var now = new DateTime(2026, 12, 18, 13, 30, 0);
    var ld3 = MakeWin("ld", 3, "雷电 3", 40004);
    var mgr = MakeMgr(new() { ld3 }, () => now, out var closed, out _);
    var ai = MakeId(ActorKind.Agy, "agy:pane:w1:p4", "w1:p4", 4001);

    mgr.SweepIdle();
    now = now.AddMinutes(4).AddSeconds(10);
    mgr.SweepIdle();
    Assert(closed.Count == 0, "should enter 60s countdown at 4m10s, not close yet");

    // 期间有只读活动（如读内存），取消倒计时并重置 5 分钟
    var r = mgr.AuthorizeAdb(ai, "ld:3", AccessClass.ReadOnly, "读内存中");
    mgr.EndAdbCall("ld:3", AccessClass.ReadOnly, r.LeaseToken, "读内存中");
    now = now.AddMinutes(2);
    mgr.SweepIdle();
    Assert(closed.Count == 0, "readonly activity must postpone auto close");

    // 连续 5 分钟无任何活动后自动关机
    now = now.AddMinutes(5).AddSeconds(5);
    mgr.SweepIdle();
    for (int i = 0; i < 30 && closed.Count == 0; i++) Thread.Sleep(50);
    Assert(closed.Count == 1 && closed[0] == "ld:3", $"expected auto close ld:3, got {closed.Count}");
});

RunTest("高优抢占：默认不等待也要先把让行通知发出去；发起方退出后抢占登记自动清掉", () =>
{
    var now = new DateTime(2026, 12, 18, 14, 0, 0);
    var ld6 = MakeWin("ld", 6, "雷电 6", 40007);
    var mgr = MakeMgr(new() { ld6 }, () => now, out _, out var notices);
    HerdrNames.Override = p => p switch { "w1:pH" => "Codex·占着", "w1:pU" => "脚本·更新", _ => null };
    try
    {
        var holder = MakeId(ActorKind.Codex, "codex:pane:w1:pH", "w1:pH", 9001);
        var updater = MakeId(ActorKind.Script, "script:pane:w1:pU", "w1:pU", 9002, "游戏更新脚本");
        var authH = mgr.AuthorizeAdb(holder, "ld:6", AccessClass.ForegroundWrite, "操作屏幕");
        Assert(authH.Allowed, "holder takes ld:6");
        mgr.EndAdbCall("ld:6", AccessClass.ForegroundWrite, authH.LeaseToken, "操作屏幕");

        // 默认 wait_seconds=0 会在第一圈就返回 preempting，通知必须在返回之前真的投递出去
        var res = mgr.Acquire("ld:6", updater, "游戏自动更新", "upd-nowait", "update", false, 0);
        string st = string.Join(",", res.GetType().GetProperties().Select(pi => pi.Name + "=" + pi.GetValue(res)));
        Assert((string)res.GetType().GetProperty("state")!.GetValue(res)! == "preempting", "should report preempting, got " + st);
        for (int i = 0; i < 40 && notices.Count == 0; i++) Thread.Sleep(50);
        Assert(notices.Count == 1 && notices[0].Pane == "w1:pH", "原窗口必须真的收到让行通知");

        // 发起方进程没了：抢占登记要自动清掉，不能把原持有者的写入永久挡死
        mgr.StampOf = pid => pid == 9002 ? new ProcessStamp(pid, 7) : new ProcessStamp(pid, 1000 + pid);
        mgr.TickMaintenance();
        var again = mgr.AuthorizeAdb(holder, "ld:6", AccessClass.ForegroundWrite, "操作屏幕");
        Assert(again.Allowed, "发起方退出后原持有者应恢复写入：" + again.RejectReason);
    }
    finally { HerdrNames.Override = null; }
});

RunTest("给窗口发通知：输入框空着才发，有草稿等一等，不需要了就算了", () =>
{
    const string bar = "\n────────────\n  状态栏";
    // 以下几种空输入框是各家客户端屏幕上的原样
    foreach (var empty in new[]
    {
        "正文\n────────────\n❯\u00a0" + bar,
        "> 上一句\n收到\n────────────\n\u001b[0m\u001b[38;5;12m>\u001b[0m\r" + bar,
        "\u001b[1m\u001b[2m› \u001b[0m上一句\n\n\u001b[0m\u001b[1m›\u001b[0m \u001b[0m\u001b[2m\u001b[38;2;220;223;228mAsk Codex to do anything\u001b[0m   \n\n  状态栏",
        "╭──────╮\n│ >      │\n╰──────╯",
    })
        Assert(HerdrNotice.InputIsEmpty(empty), "应算空：" + empty);
    foreach (var busy in new[]
    {
        null, "", "没有输入框的画面",
        "正文\n────────────\n❯ 帮我改一下" + bar,
        "正文\n────────────\n❯\u00a0\n  第二行有字" + bar,
        "要执行吗？\n❯ 1. 是\n  2. 否",
        "› 写了一半\n\n  状态栏",
        "❯ \u001b[38;5;2m绿色的字\u001b[0m\n────────",
        "│ > 写了一半 │\n╰──────╯",
    })
        Assert(!HerdrNotice.InputIsEmpty(busy), "不该算空：" + busy);

    var (run, retry) = (HerdrNotice.Run, HerdrNotice.RetryMs);
    try
    {
        HerdrNotice.RetryMs = 1;
        var sent = new List<string>();
        int reads = 0;
        HerdrNotice.Run = a =>
        {
            if (a[0] == "agent") { sent.Add(string.Join("|", a)); return (0, ""); }
            Assert(a[0] == "pane" && a[1] == "read" && a[2] == "w1:pH", string.Join(" ", a));
            return (0, "────────\n❯ " + (++reads < 3 ? "草稿" : "") + "\n────────");
        };
        Assert(HerdrNotice.Send("w1:pH", "请\"让\"出", () => true) && reads == 3 && sent.SequenceEqual(new[] { "agent|prompt|w1:pH|请\"让\"出" }),
               $"草稿清掉后发一次：读 {reads} 次，{string.Join(";", sent)}");
        sent.Clear();
        HerdrNotice.Run = a => { if (a[0] == "agent") sent.Add("x"); return (0, "❯ 草稿"); };
        int left = 5;
        Assert(!HerdrNotice.Send("w1:pH", "请让出", () => left-- > 0) && sent.Count == 0, "一直有草稿就不发");
        int tries = 0;
        HerdrNotice.Run = a => a[0] == "agent" ? (++tries, "agent_blocked") : (0, "❯");
        Assert(!HerdrNotice.Send("w1:pH", "请让出", () => true) && tries == 1, "发送出错不重发");
    }
    finally { (HerdrNotice.Run, HerdrNotice.RetryMs) = (run, retry); }
});

RunTest("远程桌面期间不自动关机，断开后重新起算 5 分钟", () =>
{
    var now = new DateTime(2026, 12, 18, 14, 10, 0);
    var ld7 = MakeWin("ld", 7, "雷电 7", 40008);
    var mgr = MakeMgr(new() { ld7 }, () => now, out var closed, out _);

    mgr.RemotePresent = true;
    mgr.SweepIdle();
    now = now.AddMinutes(12);
    mgr.SweepIdle();
    Assert(closed.Count == 0, "远控期间人在手动操作，不能自动关机");

    // 远控断开：从断开那一刻重新起算，4 分钟还不关
    mgr.RemotePresent = false;
    now = now.AddMinutes(4);
    mgr.SweepIdle();
    Assert(closed.Count == 0, "断开后应重新起算，不能立刻关机");

    now = now.AddMinutes(2);
    mgr.SweepIdle();
    for (int i = 0; i < 30 && closed.Count == 0; i++) Thread.Sleep(50);
    Assert(closed.Count == 1 && closed[0] == "ld:7", "断开满 5 分钟后才自动关机");
});

RunTest("休眠唤醒或系统对时后，空闲计时重新起算而不是醒来就关机", () =>
{
    var now = new DateTime(2026, 12, 18, 14, 30, 0);
    var ld8 = MakeWin("ld", 8, "雷电 8", 40009);
    var mgr = MakeMgr(new() { ld8 }, () => now, out var closed, out _);

    mgr.SweepIdle();
    // 睡了两小时：醒来时墙上时钟已经跳过去，旧逻辑第一拍就判成空闲到点
    now = now.AddHours(2);
    mgr.ResetTimers("测试：系统从睡眠唤醒");
    mgr.SweepIdle();
    Assert(closed.Count == 0, "醒来瞬间不能直接关机");

    now = now.AddMinutes(6);
    mgr.SweepIdle();
    for (int i = 0; i < 30 && closed.Count == 0; i++) Thread.Sleep(50);
    Assert(closed.Count == 1 && closed[0] == "ld:8", "醒来后重新空闲满 5 分钟才关");
});

RunTest("开机超时：没起来要退回租约，起来了只是没就绪要报「启动中」并保留租约", () =>
{
    var now = new DateTime(2026, 12, 18, 15, 0, 0);
    var wins = new List<TargetResolver.EmuWindow>(); // 一开始这台没在跑
    var mgr = MakeMgr(wins, () => now, out _, out _);
    bool processAppears = false; // 模拟「ldconsole 把进程拉起来了，但系统没在超时内就绪」
    mgr.PowerStartHandler = (k, _) =>
    {
        if (processAppears && wins.Count == 0) wins.Add(MakeWin("ld", 5, "雷电 5", 40010));
        return "启动超时（85 秒内未等到系统就绪）";
    };
    var ai = MakeId(ActorKind.Codex, "codex:pane:w1:pS", "w1:pS", 7001);
    var other = MakeId(ActorKind.Agy, "agy:pane:w1:pT", "w1:pT", 7002);

    // 1. 进程根本没起来：报 start_failed，并且不能留下幽灵占用等心跳超时才回收
    var r1 = mgr.Acquire("ld:5", ai, "开机测试", "boot-1", "normal", true, 0);
    Assert((string)r1.GetType().GetProperty("state")!.GetValue(r1)! == "start_failed", "进程没起来应报 start_failed");
    var free = mgr.AuthorizeAdb(other, "ld:5", AccessClass.ForegroundWrite, "操作屏幕");
    Assert(free.Allowed, "开机失败后不该留下占用：" + free.RejectReason);
    mgr.ForceRelease("ld:5");

    // 2. 进程起来了只是系统还没就绪：报 starting，租约留着不让别人插队
    processAppears = true;
    var r2 = mgr.Acquire("ld:5", ai, "开机测试", "boot-2", "normal", true, 0);
    Assert((string)r2.GetType().GetProperty("state")!.GetValue(r2)! == "starting", "起来但没就绪应报 starting");
    var blocked = mgr.AuthorizeAdb(other, "ld:5", AccessClass.ForegroundWrite, "操作屏幕");
    Assert(!blocked.Allowed, "启动中的设备应当还占在发起方手里");

    // 3. 同一个 request_id 重试：就绪后直接拿回成功，不用重开机
    var r3 = mgr.Acquire("ld:5", ai, "开机测试", "boot-2", "normal", true, 0);
    Assert((bool)r3.GetType().GetProperty("ok")!.GetValue(r3)!, "同 request_id 重试应当直接成功");
});

RunTest("状态文件损坏时自动备份隔离而不瘫痪", () =>
{
    string stateFile = Path.Combine(Log.DataDir, "state-v2.json");
    File.WriteAllText(stateFile, "{corrupt json!!!");
    var cfg = new EmuConfig { EnableGateway = false };
    var mgr = new DeviceManager(cfg, new TargetResolver());
    var st = mgr.Status();
    Assert((bool)st.GetType().GetProperty("ok")!.GetValue(st)!, "status must stay ok after corrupt file isolation");
    Assert(!File.Exists(stateFile), "corrupt state file should be moved away");
});

RunTest("雷电和 MuMu 共用 5555：按完整地址找到各自的持有人，精确监听优先于通配监听", () =>
{
    var ld = MakeWin("ld", 0, "雷电 0", 45001);
    var mu = MakeWin("mumu", 0, "MuMu 0", 45002);
    var mgr = MakeMgr(new() { ld, mu }, () => DateTime.Now, out _, out _);
    var a = MakeId(ActorKind.Codex, "codex:ld", "w9:p1", 3101);
    var b = MakeId(ActorKind.Agy, "agy:mu", "w9:p2", 3102);
    var write = AccessClass.ForegroundWrite;
    Assert(mgr.AuthorizeAdb(a, "ld:0", write, "测试").Allowed, "雷电占位");
    Assert(mgr.AuthorizeAdb(b, "mumu:0", write, "测试").Allowed, "MuMu 占位");
    var exactMu = new ListenRow(0x0100007f, 5555, mu.Pid);
    var exactLd = new ListenRow(0x0200007f, 5555, ld.Pid);
    var wildcard = new ListenRow(0, 5555, ld.Pid);
    foreach (var ldRow in new[] { wildcard, exactLd })
    foreach (var order in new[] { new[] { exactMu, ldRow }, new[] { ldRow, exactMu } })
    {
        mgr.Listens = order;
        var aKey = mgr.ResolveDeviceKeyBySerial("127.0.0.2:5555");
        var bKey = mgr.ResolveDeviceKeyBySerial("127.0.0.1:5555");
        Assert(aKey == "ld:0" && bKey == "mumu:0", $"雷电实际映到 {aKey}，MuMu 实际映到 {bKey}");
        Assert(mgr.ResolveDeviceKeyBySerial("LOCALHOST:5555") == bKey &&
            mgr.ResolveDeviceKeyBySerial("emulator-5554") == bKey, "本机别名应指向 127.0.0.1");
        Assert(mgr.AuthorizeAdb(a, aKey, write, "测试").Allowed &&
            mgr.AuthorizeAdb(b, bKey, write, "测试").Allowed, "各自写入应放行");
        Assert(!mgr.AuthorizeAdb(a, bKey, write, "测试").Allowed &&
            !mgr.AuthorizeAdb(b, aKey, write, "测试").Allowed, "跨设备写入仍拦截");
    }
    mgr.Listens = [exactMu];
    Assert(mgr.ResolveDeviceKeyBySerial("127.0.0.2:5555") == "ld:0", "快照缺少雷电时不能拿另一地址的 MuMu");
    Assert(mgr.ResolveDeviceKeyBySerial("192.168.1.2:5555") == null, "局域网真机仍旁路");
    const string tcp = "host-serial:127.0.0.2:5555:get-state";
    Assert(AdbTarget.TryParse(tcp, out var target) && target is { Kind: TargetKind.Serial, Value: "127.0.0.2:5555" } &&
        AdbProtocol.Classify(tcp).Access == AccessClass.ReadOnly, "host-serial 必须保留 TCP 端口");
    Assert(AdbTarget.TryParse("host-serial:emulator-5554:forward:tcp:7777;tcp:7777", out var alias)
        && alias is { Kind: TargetKind.Serial, Value: "emulator-5554" }, "非 TCP 序列号保持原样");
});

RunTest("ADB 5037 网关端到端代理：host:version 透传、host:kill 拦截、写入自动占位", () =>
{
    // 启动一个本地模拟上游 ADB server
    var mockUpstream = new TcpListener(IPAddress.Loopback, 0);
    mockUpstream.Start();
    int upPort = ((IPEndPoint)mockUpstream.LocalEndpoint).Port;
    int gwPort = GetFreeTcpPort();

    using var cts = new CancellationTokenSource();
    _ = Task.Run(async () =>
    {
        while (!cts.IsCancellationRequested)
        {
            var c = await mockUpstream.AcceptTcpClientAsync(cts.Token);
            _ = Task.Run(async () =>
            {
                using (c)
                {
                    var ns = c.GetStream();
                    while (true)
                    {
                        string pkt = await AdbProtocol.ReadPacketAsync(ns, cts.Token);
                        if (pkt == null) break;
                        if (pkt == "host:version")
                        {
                            await ns.WriteAsync(Encoding.ASCII.GetBytes("OKAY00040029"));
                            break;
                        }
                        if (pkt.StartsWith("host:transport"))
                        {
                            await ns.WriteAsync(Encoding.ASCII.GetBytes("OKAY"));
                            continue;
                        }
                        if (pkt.StartsWith("shell:"))
                        {
                            await ns.WriteAsync(Encoding.ASCII.GetBytes("OKAYmock_shell_ok\n"));
                            break;
                        }
                        if (pkt == "sync:")
                        {
                            await ns.WriteAsync(Encoding.ASCII.GetBytes("OKAY"));
                            // 逐帧消费客户端的 sync 请求：8 字节帧头 + 路径负载；SEND 之后还有 DATA/DONE
                            var h = new byte[8];
                            while (await AdbProtocol.ReadExactAsync(ns, h, 0, 8, cts.Token))
                            {
                                string id = Encoding.ASCII.GetString(h, 0, 4);
                                int len = (int)BitConverter.ToUInt32(h, 4);
                                if (id == "QUIT") break;
                                if (len > 0)
                                {
                                    var payload = new byte[len];
                                    if (!await AdbProtocol.ReadExactAsync(ns, payload, 0, len, cts.Token)) break;
                                }
                                if (id == "SEND")
                                {
                                    while (await AdbProtocol.ReadExactAsync(ns, h, 0, 8, cts.Token))
                                    {
                                        string did = Encoding.ASCII.GetString(h, 0, 4);
                                        int dlen = (int)BitConverter.ToUInt32(h, 4);
                                        if (did != "DATA") break;
                                        var chunk = new byte[dlen];
                                        if (!await AdbProtocol.ReadExactAsync(ns, chunk, 0, dlen, cts.Token)) break;
                                    }
                                }
                                await ns.WriteAsync(Encoding.ASCII.GetBytes(id == "SEND" ? "OKAY\0\0\0\0" : "DONE\0\0\0\0"));
                            }
                            break;
                        }
                    }
                }
            });
        }
    });

    var cfg = new EmuConfig { EnableGateway = true, GatewayPort = gwPort, UpstreamPort = upPort };
    var mgr = new DeviceManager(cfg, new TargetResolver())
    {
        WindowsOverride = () => new() { MakeWin("ld", 0, "雷电 0", 45001) },
        ProcessesOverride = () => new(),
        LockDevice = _ => new DummyLock(),
        // 网关给同进程测试客户端记的创建时间是 1，探活要对得上，否则调用一结束占位就被当成「主人已退出」回收
        StampOf = pid => new ProcessStamp(pid, pid == Environment.ProcessId ? 1 : 999),
    };
    mgr.Listens = [new(0x0100007f, 5555, 45002), new(0, 5555, 45001)];
    using var gw = new AdbGateway(cfg, mgr) { StartUpstreamServer = () => { } };    // 假上游断了也不许起 adb
    gw.Start();
    Assert(gw.IsListening, "gateway should listen: " + gw.LastError);

    // 1. host:version 透传
    using (var client = new TcpClient())
    {
        client.Connect(IPAddress.Loopback, gwPort);
        var ns = client.GetStream();
        AdbProtocol.WritePacketAsync(ns, "host:version", CancellationToken.None).GetAwaiter().GetResult();
        string st = AdbProtocol.ReadStatusAsync(ns, CancellationToken.None).GetAwaiter().GetResult();
        string ver = AdbProtocol.ReadPacketAsync(ns, CancellationToken.None).GetAwaiter().GetResult();
        Assert(st == "OKAY" && ver == "0029", $"host:version got {st} {ver}");
    }

    // 2. host:kill 被网关拦截并返回 FAIL
    using (var client = new TcpClient())
    {
        client.Connect(IPAddress.Loopback, gwPort);
        var ns = client.GetStream();
        AdbProtocol.WritePacketAsync(ns, "host:kill", CancellationToken.None).GetAwaiter().GetResult();
        string st = AdbProtocol.ReadStatusAsync(ns, CancellationToken.None).GetAwaiter().GetResult();
        string err = AdbProtocol.ReadPacketAsync(ns, CancellationToken.None).GetAwaiter().GetResult();
        Assert(st == "FAIL" && err.Contains("kill-server"), $"host:kill got {st} {err}");
    }

    // 3. host:transport:127.0.0.2:5555 + shell:input tap 1 2 -> 网关识别为 ld:0 写入，自动占位并转发
    var ldOnly = mgr.WindowsOverride;
    mgr.WindowsOverride = () => [.. ldOnly(), MakeWin("mumu", 0, "MuMu 0", 45002)];
    Assert(mgr.ToggleHumanHold("mumu:0"), "另一地址的 MuMu 已被人工占用");
    using (var client = new TcpClient())
    {
        client.Connect(IPAddress.Loopback, gwPort);
        var ns = client.GetStream();
        AdbProtocol.WritePacketAsync(ns, "host:transport:127.0.0.2:5555", CancellationToken.None).GetAwaiter().GetResult();
        string st1 = AdbProtocol.ReadStatusAsync(ns, CancellationToken.None).GetAwaiter().GetResult();
        Assert(st1 == "OKAY", "transport ok");
        AdbProtocol.WritePacketAsync(ns, "shell:input tap 1 2", CancellationToken.None).GetAwaiter().GetResult();
        string st2 = AdbProtocol.ReadStatusAsync(ns, CancellationToken.None).GetAwaiter().GetResult();
        var buf = new byte[64];
        int n = ns.Read(buf, 0, buf.Length);
        string body = Encoding.UTF8.GetString(buf, 0, n);
        Assert(st2 == "OKAY" && body.Contains("mock_shell_ok"), $"shell got {st2} {body}");
    }
    // 客户端读到回包时网关还没收尾：等这次调用真正结束（InFlight 归零）再核对归属
    ForegroundHolder Ld0() => mgr.SnapshotForUi().Single(s => s.State.DeviceKey == "ld:0").State.Foreground;
    Assert(SpinWait.SpinUntil(() => Ld0() is not { InFlight: > 0 }, TimeSpan.FromSeconds(30)), "网关调用应当收尾");
    Assert(Ld0() is { InFlight: 0, Identity.Kind: ActorKind.Test }, "写入实际归属雷电");
    mgr.ToggleHumanHold("mumu:0");
    mgr.WindowsOverride = ldOnly;

    // 4. sync 通道逐帧门禁：持续接管期间 RECV（拉取）放行，SEND（推送）拦住
    Assert(mgr.ToggleHumanHold("ld:0"), "enable human hold for sync test");
    using (var client = new TcpClient())
    {
        var ns = OpenSync(client, gwPort);
        WriteSyncFrame(ns, "RECV", "/sdcard/a.txt");
        Assert(ReadSyncStatus(ns) == "DONE", "sync RECV should pass during human hold");
    }
    using (var client = new TcpClient())
    {
        var ns = OpenSync(client, gwPort);
        WriteSyncFrame(ns, "SEND", "/sdcard/a.txt,33188");
        Assert(ReadSyncStatus(ns) == "FAIL", "sync SEND must be blocked during human hold");
    }

    // 5. adb push 的真实时序：同一条 sync 通道里先 STAT 再 SEND。
    //    旧实现只给首帧定性，整条通道当只读放行，推文件因此完全绕过门禁。
    using (var client = new TcpClient())
    {
        var ns = OpenSync(client, gwPort);
        WriteSyncFrame(ns, "STAT", "/sdcard/a.txt");
        Assert(ReadSyncStatus(ns) == "DONE", "push 的 STAT 这一步应当放行");
        WriteSyncFrame(ns, "SEND", "/sdcard/a.txt,33188");
        string sendSt = ReadSyncStatus(ns);
        Assert(sendSt == "FAIL", "同一条通道里的 SEND 必须照样被拦，实际 " + sendSt);
    }
    mgr.ToggleHumanHold("ld:0");

    // 6. 没人占用时，整个 push 流程（STAT + SEND + DATA + DONE）能正常走通
    using (var client = new TcpClient())
    {
        var ns = OpenSync(client, gwPort);
        WriteSyncFrame(ns, "STAT", "/sdcard/b.txt");
        Assert(ReadSyncStatus(ns) == "DONE", "空闲时 STAT 放行");
        WriteSyncFrame(ns, "SEND", "/sdcard/b.txt,33188");
        var body = Encoding.ASCII.GetBytes("hello-emuwarden");
        var dataHead = new byte[8];
        Encoding.ASCII.GetBytes("DATA").CopyTo(dataHead, 0);
        BitConverter.TryWriteBytes(dataHead.AsSpan(4, 4), (uint)body.Length);
        ns.Write(dataHead);
        ns.Write(body);
        var doneHead = new byte[8];
        Encoding.ASCII.GetBytes("DONE").CopyTo(doneHead, 0);
        BitConverter.TryWriteBytes(doneHead.AsSpan(4, 4), 1700000000u);
        ns.Write(doneHead);
        Assert(ReadSyncStatus(ns) == "OKAY", "空闲时整个 push 应当走通");
    }

    cts.Cancel();
    mockUpstream.Stop();
});

RunTest("光圈拖动跟随刷新节奏：空闲 250ms，运动/改矩形立刻进 15ms，停稳自动回落", () =>
{
    var now = new DateTime(2026, 12, 19, 15, 0, 0);
    var mgr = MakeMgr(new(), () => now, out _, out _);
    long tick = 10_000;
    var renderer = new OverlayRenderer(mgr) { NowMs = () => tick };
    var st = new DeviceState { DeviceKey = "ld:0" };

    // 1. 纯空闲 250ms；有脉冲 50ms
    Assert(renderer.RecommendedIntervalMs == OverlayRenderer.IdleIntervalMs, "idle should be 250ms");
    renderer.SetHasPulseForTest(true);
    Assert(renderer.RecommendedIntervalMs == OverlayRenderer.PulseIntervalMs, "pulse should be 50ms");
    renderer.SetHasPulseForTest(false);

    // 2. 首次记录窗口矩形不算移动；矩形变化立刻切 15ms
    var r1 = new Native.RECT { Left = 100, Top = 100, Right = 900, Bottom = 600 };
    var r2 = new Native.RECT { Left = 140, Top = 120, Right = 940, Bottom = 620 };
    var r3 = new Native.RECT { Left = 140, Top = 120, Right = 1040, Bottom = 720 };
    Assert(!renderer.ObserveBounds(st, r1), "first bounds observation should not trigger fast mode");
    Assert(renderer.RecommendedIntervalMs == OverlayRenderer.IdleIntervalMs, "still idle after first observation");

    Assert(renderer.ObserveBounds(st, r2), "moved bounds should trigger fast mode");
    Assert(renderer.RecommendedIntervalMs == OverlayRenderer.FastIntervalMs, "moved should be 15ms");

    // 3. 持续变尺寸继续续命
    tick += 200;
    Assert(renderer.IsFastTracking, "still fast within hold window");
    Assert(renderer.ObserveBounds(st, r3), "resized bounds should extend fast mode");
    tick += 300;
    Assert(renderer.RecommendedIntervalMs == OverlayRenderer.FastIntervalMs, "extended window still fast");

    // 4. 停止移动超过 380ms 自动回到 250ms（无脉冲）或 50ms（有脉冲）
    tick += 100;
    Assert(!renderer.ObserveBounds(st, r3), "unchanged bounds should not re-trigger");
    Assert(renderer.RecommendedIntervalMs == OverlayRenderer.IdleIntervalMs, "should drop back to 250ms after idle");
    renderer.SetHasPulseForTest(true);
    Assert(renderer.RecommendedIntervalMs == OverlayRenderer.PulseIntervalMs, "should drop back to 50ms when pulsing");

    // 5. NotifyMotion 立即切 15ms，到期自动回落
    renderer.NotifyMotion();
    Assert(renderer.RecommendedIntervalMs == OverlayRenderer.FastIntervalMs, "NotifyMotion enters 15ms immediately");
    tick += OverlayRenderer.FastHoldMs;
    Assert(renderer.RecommendedIntervalMs == OverlayRenderer.PulseIntervalMs, "NotifyMotion expires cleanly");
});

RunTest("前台持有者闲置满 5 分钟切换气泡提示", () =>
{
    const string who = "Claude";
    const string action = "执行命令";
    Assert(OverlayRenderer.IdleHolderText(who, action, 30, "") ==
        ("Claude 占用中", "上一步：执行命令（30 秒前）"), "近期操作保持旧文案");
    Assert(OverlayRenderer.IdleHolderText(who, action, 299, "").Bold == "Claude 占用中", "未满 5 分钟保持旧文案");
    Assert(OverlayRenderer.IdleHolderText(who, action, 300, "") ==
        ("Claude 闲着", "占用登记还在 · 上一步：执行命令（5 分钟前） · 你可直接操作"), "满 5 分钟切换文案");
    Assert(OverlayRenderer.IdleHolderText(who, action, 41 * 60, "+2 后台只读") ==
        ("Claude 闲着", "占用登记还在 · 上一步：执行命令（41 分钟前） · 你可直接操作 · +2 后台只读"), "长时间闲置保留后台只读提示");
});

RunTest("气泡按进程链和完整创建时间查派活登记，取最近一层，不按名称或 PID 猜", () =>
{
    string file = Path.Combine(dataDir, "调度.sqlite");
    const long birth = 134421681325025102;
    ProcessStamp[] chain = [new(100, birth + 2), new(101, birth), new(102, birth - 5)];
    Assert(TaskAttribution.Lookup(file, chain) == null && !File.Exists(file), "未安装调度时不建库");
    Directory.CreateDirectory(dataDir);
    TaskFixture.Create(file);
    var task = TaskAttribution.Lookup(file, chain);
    Assert(task == new TaskAttribution("主窗口", "具体任务", "codex", "thread-1", "near", "abc"), "应命中最近祖先");
    Assert(TaskAttribution.Lookup(file, [new(101, birth + 1)]) == null, "PID 复用时不能认错");
    Assert(TaskAttribution.Lookup(file, [chain[2]]) is { Session: null }, "没拿到会话时仍可展示主窗和任务名");
});

RunTest("主窗、任务和子代理分开显示，无凭据时不沿用模型", () =>
{
    var actor = new ToolActor("", "model", "high");
    Assert(new OperatorInfo("主窗", null, actor).Role == "窗口本人", "主窗发起");
    Assert(new OperatorInfo("主窗", "任务", actor).Role == "后台任务本人", "任务发起");
    Assert(new OperatorInfo("主窗", "任务", actor with { Agent = "checker" }).Role == "子代理 checker", "子代理发起");
    Assert(new OperatorInfo("主窗", "任务", null).Selection == "操作者未确认", "没拿到调用不填派活数据");
});

RunTest("每条新命令查到是谁之前沿用上一次的，久查不到才算没认出来", () =>
{
    var (query, hold) = (OperationTrace.Query, OperationTrace.HoldMs);
    try
    {
        ToolActor main = new("", "opus", "high"), sub = new("checker", "haiku", "medium");
        OperationTrace Op(string device = "test:hold") => new(DateTime.Now, device, "adb");
        ToolActor Wait(OperationTrace op, ToolActor want)
        {
            for (int i = 0; i < 200 && op.Resolve("claude", "s1") != want; i++) Thread.Sleep(10);
            return op.Resolve("claude", "s1");
        }

        OperationTrace.Query = _ => Task.FromResult(main);
        var first = Op();
        Assert(first.Resolve("claude", "s1") == null, "从没认出来过就不能猜");
        Assert(Wait(first, main) == main, "查到后显示查到的");

        var answer = new TaskCompletionSource<ToolActor>();
        OperationTrace.Query = _ => answer.Task;
        var second = Op();
        Assert(second.Resolve("claude", "s1") == main && second.Resolve("claude", "s1") == main, "查的过程中沿用上一次的");
        Assert(Op().Resolve("claude", "s2") == null, "换了会话不沿用");
        Assert(Op("test:hold2").Resolve("claude", "s1") == null, "换了设备不沿用");
        answer.SetResult(sub);
        Assert(Wait(second, sub) == sub, "查到换了人就立刻改");

        OperationTrace.Query = _ => Task.FromResult<ToolActor>(null);
        OperationTrace.HoldMs = 300;
        var third = Op();
        Assert(third.Resolve("claude", "s1") == sub, "没查到时先沿用");
        Assert(Wait(third, null) == null, "一直查不到就写没认出来");
        Assert(Op().Resolve("claude", "s1") == null, "后面的命令也不能把过期的名字续上");
    }
    finally { (OperationTrace.Query, OperationTrace.HoldMs) = (query, hold); }
});

RunTest("同一租约按操作替换归属，其他窗口读屏或被拦不覆盖持有人", () =>
{
    var now = DateTime.Now;
    var win = MakeWin("ld", 7, "雷电 7", 40008);
    var mgr = MakeMgr(new() { win }, () => now, out _, out _);
    mgr.WindowOfOverride = _ => win;
    var owner = MakeId(ActorKind.Codex, "codex:1", "w9:p1", 3101);
    var other = MakeId(ActorKind.Codex, "codex:2", "w9:p2", 3102);
    mgr.Acquire("ld:7", owner, "测试", "req00123", "normal", false, 0);
    var fg = mgr.SnapshotForUi().First().State.Foreground;
    var first = fg.Trace;
    var adb = mgr.AuthorizeAdb(owner, "ld:7", AccessClass.ForegroundWrite, "操作屏幕", "shell:input tap 31 72");
    Assert(adb.Allowed && first != null && fg.Trace != first, "不能拿领用者当后续操作者");
    var second = fg.Trace;
    mgr.ReadBegin("ld:7", other);
    Assert(!mgr.AuthorizeAdb(other, "ld:7", AccessClass.ForegroundWrite, "操作屏幕").Allowed && fg.Trace == second, "其他窗口不覆盖");
    mgr.ReadBegin("ld:7", owner);
    Assert(fg.Trace.IsReadTool && fg.Trace != second, "持有者读屏切换到本次调用");
});

RunTest("深色分栏：宽窄切换、长任务名、操作者和独立接管按钮", () =>
{
    var info = new OperatorInfo(new string('主', 60), new string('子', 80), new ToolActor("agent-0", "kimi-code/kimi-for-coding", "high"));
    var bar = new OccupancyBar(info, "占用中", "读屏辅助（10 秒前）", "+2 后台只读");
    Assert(OccupancyBar.ParentSpace(400, 900, 1200) == 172, "长名称给子任务留宽度");
    foreach (float dpi in new[] { 1f, 1.25f, 1.5f, 2f })
    foreach (int width in new[] { 320, 400, 502, 640, 760, 900, 1600 })
    foreach (int btnCount in new[] { 1, 2 })
    {
        var size = OccupancyBar.Fit(width, dpi, btnCount);
        Assert(size.PanelWidth + size.ButtonsTotalWidth <= width && size.Gap > 0, $"按钮必须分离且不越界 w={width} dpi={dpi} n={btnCount}");
        Assert(size.PanelWidth / size.Scale >= 255, $"模型和档位空间不足 w={width} dpi={dpi} n={btnCount} actual={size.PanelWidth / size.Scale}");
        if (dpi == 1 && width == 900 && btnCount == 1)
            Assert(!size.Stacked && size.Height == 70 && size.ButtonWidth == 100 && size.Gap == 8, "02 设计稿尺寸");
        if (width <= 502 && btnCount == 1) Assert(size.Stacked, "窄窗状态移到底部");
        using var bmp = new System.Drawing.Bitmap(size.Width, size.Height);
        using var g = System.Drawing.Graphics.FromImage(bmp);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        bar.Draw(g, size);
        int bx = size.PanelWidth + size.Gap;
        for (int i = 0; i < btnCount; i++)
        {
            var st = g.Save();
            g.TranslateTransform(bx, 0);
            OccupancyBar.DrawButton(g, size, btnCount == 2 && i == 1 ? BarButton.CancelClose() : BarButton.HoldHuman());
            g.Restore(st);
            Assert(bmp.GetPixel(bx - Math.Max(1, size.Gap / 2), size.Height / 2).A == 0, $"按钮外留空 w={width} dpi={dpi} n={btnCount} i={i}");
            Assert(bmp.GetPixel(bx + size.ButtonWidth / 2, size.Height / 2).A == 255, $"按钮内有独立底板 w={width} dpi={dpi} n={btnCount} i={i}");
            bx += size.ButtonWidth + size.Gap;
        }
        Assert(bmp.GetPixel(size.PanelWidth / 2, size.Height / 2).A == 255, "文字底板不透字");
    }
});

RunTest("统一深色大卡片：所有可见状态共用 OccupancyBar 且不虚构空闲任务，生成离线预览", () =>
{
    var now = new DateTime(2026, 12, 20, 22, 0, 0);
    var win = MakeWin("ld", 0, "雷电 0", 40001);
    var mgr = MakeMgr(new() { win }, () => now, out _, out _);
    var renderer = new OverlayRenderer(mgr);
    var aiId = MakeId(ActorKind.Agy, "agy:pane:w1:p1", "w1:p1", 5001, "示例·待办盘点");
    var scriptId = new ClientIdentity { Kind = ActorKind.Script, ActorKey = "script:1", DisplayName = "脚本工具" };

    DeviceSnapshot Snap(Action<DeviceState> setup)
    {
        var st = new DeviceState { DeviceKey = "ld:0", DisplayName = "雷电 0", LastAnyActivityAt = now };
        setup(st);
        var readers = st.Readers.Values.ToList();
        int pauseSec = st.HumanLastInputAt is DateTime hi && hi.AddSeconds(30) > now ? (int)Math.Ceiling((hi.AddSeconds(30) - now).TotalSeconds) : 0;
        int consentSec = st.Consent != null && st.Consent.Deadline > now ? (int)Math.Ceiling((st.Consent.Deadline - now).TotalSeconds) : 0;
        return new DeviceSnapshot { Window = win, State = st, LiveReaders = readers, HumanPauseSeconds = pauseSec, ConsentSeconds = consentSec };
    }

    var cases = new List<(string Label, DeviceSnapshot Snap, bool ExpectRing, string[] ExpectBtns)>
    {
        ("01 空闲", Snap(_ => { }), false, ["hold_human"]),
        ("02 前台占用中（无解析回退）", Snap(s => s.Foreground = new ForegroundHolder { Identity = aiId, Label = "示例流程实测", LastAction = "启动应用", LastActivityAt = now, InFlight = 1 }), true, ["hold_human"]),
        ("03 前台无身份（脚本）", Snap(s => s.Foreground = new ForegroundHolder { Identity = scriptId, Label = "本地脚本", LastAction = "操作屏幕", LastActivityAt = now, InFlight = 1 }), true, ["hold_human"]),
        ("04 前台闲着（满 5 分钟）", Snap(s => s.Foreground = new ForegroundHolder { Identity = aiId, LastAction = "操作屏幕", LastActivityAt = now.AddMinutes(-8), InFlight = 0 }), true, ["hold_human"]),
        ("05 后台只读（无身份）", Snap(s => s.Readers["r1"] = new ReaderActivity { Token = "r1", Identity = new ClientIdentity { Kind = ActorKind.Other, ActorKey = "u1", DisplayName = "未知调用方" }, Action = "读内存中", LastActivityAt = now }), true, ["hold_human"]),
        ("06 人工临时暂停 30 秒", Snap(s => { s.HumanLastInputAt = now.AddSeconds(-6); s.Foreground = new ForegroundHolder { Identity = aiId, LastAction = "操作屏幕", LastActivityAt = now.AddSeconds(-5) }; }), true, ["hold_human"]),
        ("07 持续接管", Snap(s => s.HumanHold = true), true, ["release_human"]),
        ("08 AI 申请使用", Snap(s => { s.HumanLastInputAt = now.AddSeconds(-10); s.Consent = new PendingConsent { Requester = aiId, Action = "点击进入副本", RequestedAt = now.AddSeconds(-1), Deadline = now.AddSeconds(9) }; }), true, ["consent_yes", "consent_no"]),
        ("09 高优游戏更新抢占", Snap(s => { s.Foreground = new ForegroundHolder { Identity = aiId, LastAction = "操作屏幕", LastActivityAt = now }; s.Preemption = new PendingPreemption { Requester = scriptId, RequestedAt = now.AddSeconds(-12), Deadline = now.AddSeconds(18) }; }), true, ["hold_human"]),
        ("10 自动关机倒计时", Snap(s => s.AutoCloseDeadline = now.AddSeconds(42)), true, ["hold_human", "cancel_close"]),
    };

    var renderedWide = new List<(string Label, OccupancyBar Bar, List<BarButton> Buttons)>();
    foreach (var c in cases)
    {
        var v = renderer.ComputeVisualForTest(c.Snap, now, out _, out _);
        Assert(v.Bar != null, $"{c.Label}: 必须使用统一 OccupancyBar");
        Assert(v.ShowRing == c.ExpectRing, $"{c.Label}: 光圈显示规则不能改，expected={c.ExpectRing} actual={v.ShowRing}");
        var actualBtns = v.Buttons.Select(b => b.Id).ToArray();
        Assert(actualBtns.SequenceEqual(c.ExpectBtns), $"{c.Label}: 按钮不符 expected=[{string.Join(",", c.ExpectBtns)}] actual=[{string.Join(",", actualBtns)}]");
        renderedWide.Add((c.Label, v.Bar, v.Buttons.Select(b => b.Style).ToList()));
    }

    // 校验空闲不虚构任务/模型/档位
    var idleBar = renderedWide[0].Bar;
    Assert(idleBar.Info == null && idleBar.State == "空闲" && idleBar.Action == "无人占用", "空闲状态不能虚构任务");

    // 补充有完整 OperatorInfo 的前台占用和只读样例（用于离线渲染对比截图）
    var sampleActor = new ToolActor("", "gemini-4-neon", "high");
    var sampleInfo = new OperatorInfo("示例·待办盘点", "示例流程：有一页没跳过；切页后黑屏卡死", sampleActor);
    renderedWide.Insert(1, ("01b 前台占用中（完整操作者）", new OccupancyBar(sampleInfo, "占用中", "启动应用（刚刚）", ""), [BarButton.HoldHuman()]));
    renderedWide.Insert(5, ("04b 后台只读（完整操作者）", new OccupancyBar(sampleInfo, "只读", "读内存中", "2 项后台只读", Accent: Theme.Of(ActorKind.Agy)), [BarButton.HoldHuman()]));

    string previewDir = Environment.GetEnvironmentVariable("EMUWARDEN_PREVIEW_DIR");
    if (!string.IsNullOrEmpty(previewDir))
    {
        Directory.CreateDirectory(previewDir);
        void RenderSheet(string filename, int sheetWidth, IReadOnlyList<(string Label, OccupancyBar Bar, List<BarButton> Buttons, int Width, float Dpi)> items)
        {
            int pad = 20, labelH = 22, gapY = 16;
            var layouts = items.Select(it => OccupancyBar.Fit(it.Width, it.Dpi, it.Buttons.Count)).ToList();
            int totalH = pad + layouts.Sum(l => l.Height + labelH + gapY);
            using var sheet = new System.Drawing.Bitmap(sheetWidth, totalH);
            using var g = System.Drawing.Graphics.FromImage(sheet);
            g.Clear(Color.FromArgb(14, 17, 23));
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
            using var lf = new System.Drawing.Font("Microsoft YaHei UI", 12f, System.Drawing.FontStyle.Regular, System.Drawing.GraphicsUnit.Pixel);
            using var lb = new System.Drawing.SolidBrush(Color.FromArgb(148, 163, 184));
            int y = pad;
            for (int i = 0; i < items.Count; i++)
            {
                var it = items[i];
                var lay = layouts[i];
                g.DrawString(it.Label, lf, lb, pad, y);
                y += labelH;
                var s0 = g.Save();
                g.TranslateTransform(pad, y);
                it.Bar.Draw(g, lay);
                int bx = lay.PanelWidth + lay.Gap;
                for (int b = 0; b < it.Buttons.Count; b++)
                {
                    var sb = g.Save();
                    g.TranslateTransform(bx, 0);
                    OccupancyBar.DrawButton(g, lay, it.Buttons[b]);
                    g.Restore(sb);
                    bx += lay.ButtonWidth + lay.Gap;
                }
                g.Restore(s0);
                y += lay.Height + gapY;
            }
            sheet.Save(Path.Combine(previewDir, filename), System.Drawing.Imaging.ImageFormat.Png);
        }

        RenderSheet("states-wide-900.png", 940,
            renderedWide.Select(x => (x.Label, x.Bar, x.Buttons, 900, 1f)).ToList());

        var narrowItems = new List<(string Label, OccupancyBar Bar, List<BarButton> Buttons, int Width, float Dpi)>();
        var pick = new[] { renderedWide[0], renderedWide[1], renderedWide[9], renderedWide[11] }; // 空闲、完整占用、AI 申请、倒计时
        foreach (var (w, dpi) in new[] { (320, 1f), (400, 1f), (502, 1f), (640, 1f), (760, 1f), (900, 1.5f) })
        foreach (var p in pick)
            narrowItems.Add(($"{p.Label}  [w={w} dpi={dpi:0.##}]", p.Bar, p.Buttons, w, dpi));
        RenderSheet("narrow-and-dpi.png", 960, narrowItems);
    }
});

RunTest("power 安全边界：两厂商 stop/restart 在占用、人工接管、画面输入、只读期间均不触达厂商", () =>
{
    foreach (string kind in new[] { "ld", "mumu" })
    foreach (string action in new[] { "stop", "restart" })
    foreach (string condition in new[] { "owner", "human_hold", "human_input", "reader" })
    {
        var now = DateTime.Now;
        var win = MakeWin(kind, 9, "fixture", 49009);
        string key = kind + ":9";
        var mgr = MakeMgr(new() { win }, () => now, out var closed, out _);
        mgr.WindowOfOverride = _ => win;
        mgr.InScreenArea = (_, _, _) => true;
        var owner = MakeId(ActorKind.Codex, "owner", null, 39001);
        var other = MakeId(ActorKind.Claude, "other", null, 39002);
        int starts = 0;
        mgr.PowerStartHandler = (_, _) => { starts++; return null; };
        if (condition == "owner")
            Assert(mgr.AuthorizeAdb(owner, key, AccessClass.ForegroundWrite, "fixture").Allowed, "fixture owner");
        if (condition == "human_hold") mgr.ToggleHumanHold(key);
        if (condition == "human_input") mgr.OnHumanInput(win.Hwnd, new Native.POINT(100, 100), false);
        if (condition == "reader")
            Assert(mgr.AuthorizeAdb(owner, key, AccessClass.ReadOnly, "fixture").Allowed, "fixture reader");
        string result = System.Text.Json.JsonSerializer.Serialize(mgr.Power(key, action, other, false));
        Assert(result.Contains("\"ok\":false") && result.Contains("\"state\":\"busy\""), $"{key} {action} {condition}: {result}");
        Assert(closed.Count == 0 && starts == 0, "拒绝必须发生在厂商调用之前");
    }
});

RunTest("power 正常操作与失败重试：两厂商空闲关机、重启顺序、厂商失败后可重试", () =>
{
    foreach (string kind in new[] { "ld", "mumu" })
    {
        var now = DateTime.Now;
        var win = MakeWin(kind, 9, "fixture", 49009);
        string key = kind + ":9";
        var wins = new List<TargetResolver.EmuWindow> { win };
        var mgr = MakeMgr(wins, () => now, out _, out _);
        var caller = MakeId(ActorKind.Manual, "manual", null, 39003);
        var calls = new List<string>();
        bool fail = true;
        mgr.PowerStopHandler = (_, _, _) =>
        {
            calls.Add("stop");
            if (fail) return "fixture failure";
            wins.Clear();
            return null;
        };
        mgr.PowerStartHandler = (_, _) => { calls.Add("start"); wins.Add(win); return null; };
        string result = System.Text.Json.JsonSerializer.Serialize(mgr.Power(key, "restart", caller, false));
        Assert(result.Contains("stop_failed") && calls.SequenceEqual(new[] { "stop" }), "关机失败不得继续启动");
        fail = false;
        calls.Clear();
        result = System.Text.Json.JsonSerializer.Serialize(mgr.Power(key, "restart", caller, false));
        Assert(result.Contains("\"ok\":true") && calls.SequenceEqual(new[] { "stop", "start" }), "异常之后允许按先停后启重试");
        calls.Clear();
        result = System.Text.Json.JsonSerializer.Serialize(mgr.Power(key, "stop", caller, false));
        Assert(result.Contains("\"ok\":true") && calls.SequenceEqual(new[] { "stop" }), "人工调用正常关机");
    }
});

RunTest("释放后再要求关机：开着就真关，不能关时保留并说明，没开才回已离线", () =>
{
    foreach (string kind in new[] { "ld", "mumu" })
    foreach (string condition in new[] { "idle", "unknown", "reader", "human_hold", "human_input", "maintenance", "offline", "other_owner", "close_failed" })
    {
        var now = DateTime.Now;
        var win = MakeWin(kind, 9, "fixture", 49009);
        string key = kind + ":9";
        var wins = new List<TargetResolver.EmuWindow> { win };
        var mgr = MakeMgr(wins, () => now, out var closed, out _);
        mgr.WindowOfOverride = _ => win;
        mgr.InScreenArea = (_, _, _) => true;
        var me = MakeId(ActorKind.Codex, "me", null, 39001);
        var other = MakeId(ActorKind.Claude, "other", null, 39002);
        string Release(bool close) => System.Text.Json.JsonSerializer.Serialize(mgr.Release(key, null, me, close));
        // unknown：管家里从没有过这台的记录
        if (condition != "unknown")
        {
            Assert(mgr.Acquire(key, me, "fixture", "req-me", null, false, 0) != null, "fixture owner");
            Assert(Release(false).Contains("left_running"), "先释放不关机");
        }
        if (condition == "reader")
            Assert(mgr.AuthorizeAdb(other, key, AccessClass.ReadOnly, "fixture").Allowed, "fixture reader");
        if (condition == "human_hold") mgr.ToggleHumanHold(key);
        if (condition == "human_input") mgr.OnHumanInput(win.Hwnd, new Native.POINT(100, 100), false);
        if (condition == "maintenance") mgr.LockDevice = _ => null;
        if (condition == "offline") wins.Clear();
        if (condition == "other_owner")
            Assert(mgr.Acquire(key, other, "fixture", "req-other", null, false, 0) != null, "fixture other");
        if (condition == "close_failed") mgr.PowerStopHandler = (_, _, _) => "fixture failure";

        string result = Release(true);
        string expected = condition switch
        {
            "idle" or "unknown" => "\"outcome\":\"closed\"",
            "offline" => "\"outcome\":\"already_offline\"",
            "other_owner" => "\"state\":\"invalid_lease\"",
            "close_failed" => "\"state\":\"close_unconfirmed\"",
            _ => "\"outcome\":\"preserved_busy\"",
        };
        Assert(result.Contains(expected), $"{key} {condition}: {result}");
        Assert(closed.SequenceEqual(condition is "idle" or "unknown" ? new[] { key } : Array.Empty<string>()), $"{key} {condition}: 关机调用不对");
        if (condition == "idle")
            Assert(Release(false).Contains("left_running"), "不带关机的重复释放行为不变");
    }
});

// ===== 独立运行：路径配置、没有 Herdr / 调度库、厂商直开直关、状态接口 =====

string Temp(string name)
{
    string dir = Path.Combine(dataDir, name + "-" + Guid.NewGuid().ToString("N")[..8]);
    Directory.CreateDirectory(dir);
    return dir;
}

string Touch(params string[] parts)
{
    string file = Path.Combine(parts);
    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
    File.WriteAllText(file, "");
    return file;
}

AppPaths PathsIn(string install, Dictionary<string, string> env, params string[] ld) =>
    new(install, env.GetValueOrDefault, () => ld, () => Array.Empty<string>());

RunTest("配置缺失：用不含个人路径的默认值，没装的东西按没有处理", () =>
{
    string root = Temp("missing"), local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    var p = PathsIn(Path.Combine(root, "EmuWarden"), new() { ["PATH"] = root });
    Assert(p.DataDir == Path.Combine(local, "EmuWarden"), p.DataDir);
    Assert(p.LockFile == Path.Combine(local, "emu-update.lock"), p.LockFile);
    Assert(p.CacheDir == Path.Combine(p.DataDir, "cache"), p.CacheDir);
    Assert(p.HerdrExe == null && p.LdPlayerDir == null && p.MuMuDir == null, "没装的应返回 null");
    Assert(p.ClaudeSessionDir("claude.exe").EndsWith(Path.Combine(".claude", "sessions")), "默认会话目录");

    // 自动发现：安装目录旁的 herdr、数据目录旁的调度库
    string herdr = Touch(root, "herdr", "bin", "herdr.exe");
    Assert(p.HerdrExe == herdr, "应找到旁边的 herdr");
    string ld = Path.GetDirectoryName(Touch(root, "ld", "ldconsole.exe"))!;
    Assert(PathsIn(root, new(), Path.Combine(root, "nowhere"), ld).LdPlayerDir == ld, "雷电自动发现");
});

RunTest("配置：自动反向转发默认关闭，端口数组校验与路径优先级", () =>
{
    var path = EmuConfig.ConfigPath;
    Directory.CreateDirectory(Log.DataDir);
    string root = Temp("reverse");
    var pathsFile = Path.Combine(root, "paths.json");
    try
    {
        Assert(EmuConfig.Load().AutoReversePorts.Length == 0, "默认关闭");
        File.WriteAllText(path, """{"AutoReversePorts":[1,65535,1]}""");
        Assert(EmuConfig.Load().AutoReversePorts.SequenceEqual(new[] { 1, 65535 }), "端口去重");
        File.WriteAllText(pathsFile, """{"AutoReversePorts":[]}""");
        Assert(PathsIn(root, new()).AutoReversePorts.Length == 0, "显式空数组");
        File.WriteAllText(pathsFile, """{"autoreverseports":[9090]}""");
        Assert(PathsIn(root, new()).AutoReversePorts.Single() == 9090, "路径配置大小写");
        File.WriteAllText(pathsFile, """{"AutoReversePorts":[0]}""");
        try { _ = PathsIn(root, new() { ["EMUWARDEN_SANDBOX"] = root }); throw new Exception("隔离实例误收坏端口"); }
        catch (IsolationException e) { Assert(e.Message.Contains("AutoReversePorts"), e.Message); }
        foreach (string bad in new[] { "null", "false", "1", "[0]", "[-1]", "[65536]", "[1.5]", "[true]", "[\"1\"]" })
        {
            string json = "{\"AutoReversePorts\":" + bad + "}";
            File.WriteAllText(path, json);
            File.WriteAllText(pathsFile, json);
            foreach (Action read in new Action[] { () => EmuConfig.Load(), () => PathsIn(root, new()) })
            {
                try { read(); throw new Exception("误收 " + bad); }
                catch (InvalidDataException e) { Assert(e.Message.Contains("AutoReversePorts"), e.Message); }
            }
        }
    }
    finally { File.Delete(path); }
});

RunTest("配置自定义：paths.json 优先于 config.json 和自动发现；写坏直接报错", () =>
{
    string root = Temp("custom"), data = Path.Combine(root, "data"), install = Path.Combine(root, "app");
    Directory.CreateDirectory(install);
    Directory.CreateDirectory(data);
    string fromPaths = Path.GetDirectoryName(Touch(root, "ld-a", "ldconsole.exe"))!;
    string fromConfig = Path.GetDirectoryName(Touch(root, "ld-b", "ldconsole.exe"))!;
    string herdr = Touch(root, "custom-herdr.exe"), sessions = Path.Combine(root, "sessions");
    File.WriteAllText(Path.Combine(data, "config.json"), System.Text.Json.JsonSerializer.Serialize(new
    { LdPlayerDir = fromConfig, HerdrBin = herdr, CacheDir = Path.Combine(root, "c2") }));
    File.WriteAllText(Path.Combine(install, "paths.json"), System.Text.Json.JsonSerializer.Serialize(new
    {
        DataDir = data,
        LockFile = Path.Combine(root, "x.lock"),
        LdPlayerDir = fromPaths,
        ClaudeSessionDirs = new Dictionary<string, string> { ["claude-x.exe"] = sessions },
    }));
    var p = PathsIn(install, new() { ["PATH"] = "" }, fromConfig);
    Assert(p.DataDir == data && p.LockFile == Path.Combine(root, "x.lock"), "数据目录与锁按 paths.json");
    Assert(p.LdPlayerDir == fromPaths, "paths.json 优先");
    Assert(p.HerdrExe == herdr && p.CacheDir == Path.Combine(root, "c2"), "其次 config.json");
    Assert(p.ClaudeSessionDir("claude-x.exe") == sessions, "按进程名另指会话目录");

    File.WriteAllText(Path.Combine(install, "paths.json"), "{坏的");
    bool threw = false;
    try { PathsIn(install, new()); } catch (System.Text.Json.JsonException) { threw = true; }
    Assert(threw, "paths.json 写坏不能悄悄退回默认值");
});

RunTest("没有 Herdr：不启动它、不记错误日志，占用和拦截照常，显示客户端或进程名", () =>
{
    var exe = HerdrNames.Exe;
    HerdrNames.Exe = () => null;
    try
    {
        int Errors() => Directory.Exists(Log.Dir)
            ? Directory.GetFiles(Log.Dir).Sum(f => File.ReadAllLines(f).Count(l => l.Contains("Herdr 窗口名失败"))) : 0;
        int before = Errors();
        var now = DateTime.Now;
        var mgr = MakeMgr(new() { MakeWin("ld", 20, "雷电 20", 50020) }, () => now, out _, out _);
        var a = MakeId(ActorKind.Codex, "codex:1", "w9:p1", 51001, "Codex");
        var b = MakeId(ActorKind.Script, "script:fish.py", null, 51002, "脚本 fish.py");
        Assert(mgr.AuthorizeAdb(a, "ld:20", AccessClass.ForegroundWrite, "操作屏幕").Allowed, "首个写入占位");
        var denied = mgr.AuthorizeAdb(b, "ld:20", AccessClass.ForegroundWrite, "操作屏幕");
        Assert(!denied.Allowed && denied.RejectReason.Contains("Codex"), denied.RejectReason);
        Assert(a.FormatWho() == "Codex" && b.FormatWho() == "脚本 fish.py", a.FormatWho() + " / " + b.FormatWho());
        Assert(OperatorInfo.For(a, null).Parent == "Codex", "气泡不写「窗口名未确认」");
        Thread.Sleep(200);
        Assert(Errors() == before, "没装 Herdr 不该刷错误日志");
    }
    finally { HerdrNames.Exe = exe; }
});

RunTest("没有调度数据库或结构不符：按没有后台任务处理", () =>
{
    var chain = new[] { new ProcessStamp(101, 134421681325025102) };
    string root = Temp("sched"), missing = Path.Combine(root, "none.sqlite"), junk = Path.Combine(root, "junk.sqlite");
    File.WriteAllText(junk, "这不是数据库");
    Assert(new SchedulerDatabaseSource(() => missing).Find(chain) == null, "库不存在");
    Assert(!File.Exists(missing), "只读查询不能顺手建库");
    Assert(new SchedulerDatabaseSource(() => junk).Find(chain) == null, "结构不符");
    string good = Path.Combine(root, "good.sqlite");
    TaskFixture.Create(good);
    Assert(new SchedulerDatabaseSource(() => good).Find(chain)?.Child == "具体任务", "有库时照常显示任务名");
});

RunTest("厂商直开直关只记录：管家发起的不记，状态接口带版本号和新字段", () =>
{
    var now = DateTime.Now;
    var wins = new List<TargetResolver.EmuWindow> { MakeWin("ld", 30, "雷电 30", 52030) };
    var mgr = MakeMgr(wins, () => now, out var closed, out _);
    var caller = MakeId(ActorKind.Manual, "manual", null, 53001);
    mgr.PowerStartHandler = (k, _) => { wins.Add(MakeWin("ld", int.Parse(k[3..]), k, 52100)); return null; };
    mgr.PowerStopHandler = (k, w, _) => { wins.RemoveAll(x => TargetResolver.KeyOf(x) == k); return null; };
    System.Text.Json.JsonElement Status() => System.Text.Json.JsonSerializer.SerializeToElement(mgr.Status());
    string Records() => string.Join(",", Status().GetProperty("external_power").EnumerateArray()
        .Select(e => e.GetProperty("device").GetString() + ":" + e.GetProperty("action").GetString()));
    void Sweep(int times = 1) { for (int i = 0; i < times; i++) { now = now.AddSeconds(5); mgr.SweepIdle(); } }

    Sweep();
    Assert(Records() == "", "启动时已经开着的不算：" + Records());

    mgr.Power("ld:31", "start", caller, false);
    Sweep();
    mgr.Power("ld:31", "stop", caller, false);
    Sweep(3);
    Assert(Records() == "", "管家发起的开关机不记：" + Records());

    wins.Add(MakeWin("mumu", 1, "MuMu #1", 52201));
    Sweep();
    Assert(Records() == "mumu:1:start", Records());
    wins.RemoveAll(w => w.Kind == "mumu");
    Sweep();
    Assert(Records() == "mumu:1:start", "只漏一轮不算关机");
    Sweep();
    Assert(Records() == "mumu:1:stop,mumu:1:start", Records());

    wins.Clear();
    wins.Add(MakeWin("ld", 30, "雷电 30", 52999));
    mgr.StampOf = pid => pid == 52030 ? null : new ProcessStamp(pid, 1000 + pid);
    Sweep();
    Assert(Records().StartsWith("ld:30:restart"), "两轮之间关了又开：" + Records());
    Assert(closed.Count == 0 && wins.Count == 1, "只记录，不关");

    // device_job 持有租约时走 power 开机，算管家发起的
    int before = Status().GetProperty("external_power").GetArrayLength();
    Assert(mgr.Acquire("ld:33", caller, "装包", "req-job", null, false, 0) != null, "先领用关着的设备");
    mgr.Power("ld:33", "start", caller, false);
    Sweep(3);
    Assert(Status().GetProperty("external_power").GetArrayLength() == before, "租约内开机不算外部：" + Records());
    mgr.Release("ld:33", null, caller, false);

    Assert(mgr.Acquire("ld:30", caller, "刷图", "req-status", null, false, 0) != null, "领用");
    var st = Status();
    Assert(st.GetProperty("api_version").GetInt32() == 1 && !st.GetProperty("global_paused").GetBoolean(), "版本号");
    var row = st.GetProperty("devices").EnumerateArray().Single(d => d.GetProperty("device").GetString() == "ld:30");
    // EmuWarden.exe status 的输出被外部更新脚本直接解析，这些字段是对外接口
    foreach (var name in new[] { "device", "running", "visible", "pid", "hwnd", "human_hold", "owner_pane", "state", "owner", "owner_action", "owner_idle_seconds", "readers_count", "auto_close_in",
                                 "human_pause_seconds", "update_preempting",
                                 "window", "label", "acquired_at", "last_action_at", "last_contact", "external_power" })
        Assert(row.TryGetProperty(name, out _), "缺字段 " + name);
    Assert(row.GetProperty("label").GetString() == "刷图" && row.GetProperty("acquired_at").GetDateTime() == now, row.ToString());
});

RunTest("C# 与 MCP 读同一份配置、锁同一个更新锁文件", () =>
{
    string root = Temp("lock"), install = Path.Combine(root, "app"), lockFile = Path.Combine(root, "shared", "u.lock");
    Directory.CreateDirectory(install);
    File.WriteAllText(Path.Combine(install, "paths.json"),
        System.Text.Json.JsonSerializer.Serialize(new { DataDir = Path.Combine(root, "data"), LockFile = lockFile }));

    string repo = AppContext.BaseDirectory;
    while (!Directory.Exists(Path.Combine(repo, "emuwarden_mcp"))) repo = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(repo))!;

    (string Out, int Code) Python(bool useConfig)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("python")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var a in new[]
        {
            "-B", "-X", "utf8", "-c",
            "import sys; sys.path.insert(0, sys.argv[1])\n" +
            "import emuwarden_paths, legacy_guard\n" +
            "print(emuwarden_paths.current().data_dir); print(emuwarden_paths.current().lock_file)\n" +
            "try:\n    with legacy_guard.maintenance_range('ld:0'): print('free')\n" +
            "except legacy_guard.LegacyBusy: print('busy')",
            Path.Combine(repo, "emuwarden_mcp"),
        }) psi.ArgumentList.Add(a);
        psi.Environment.Remove("EMUWARDEN_DATA_DIR");
        psi.Environment.Remove("EMUWARDEN_SANDBOX");
        if (useConfig) psi.Environment["EMUWARDEN_PATHS_FILE"] = Path.Combine(install, "paths.json");
        using var proc = System.Diagnostics.Process.Start(psi)!;
        string output = proc.StandardOutput.ReadToEnd().Replace("\r", "").Trim();
        proc.WaitForExit();
        return (output, proc.ExitCode);
    }

    var cs = PathsIn(install, new());
    Assert(cs.LockFile == lockFile, cs.LockFile);
    using (DeviceRangeLock.TryAcquire("ld:0", cs.LockFile))
    {
        var held = Python(true);
        Assert(held.Code == 0 && held.Out == $"{cs.DataDir}\n{lockFile}\nbusy", "C# 持锁时 Python 应看到忙：" + held.Out);
    }
    Assert(Python(true).Out.EndsWith("\nfree"), "释放后应可用");
});

RunTest("客户端进程名走配置：默认只认官方名，登记的别名认成同一家", () =>
{
    string root = Temp("clients");
    var chain = new List<ProcInfo> { new() { Pid = 41, Name = "claude-alt.exe" } };
    var plain = PathsIn(root, new());
    Assert(Classifier.Identify(chain, plain).Kind == ActorKind.Other, "没登记的进程名不认");
    Assert(plain.IsClientProcess("claude", "CLAUDE.exe") && plain.IsClientProcess("kimi", "kimi.exe"), "官方名");

    File.WriteAllText(Path.Combine(root, "paths.json"),
        """{"ClientProcessNames":{"claude":["claude-alt.exe"],"codex":["codex-x.exe"]}}""");
    var custom = PathsIn(root, new());
    var actor = Classifier.Identify(chain, custom);
    Assert(actor.Kind == ActorKind.Claude && actor.Key == "claude:41", actor.Key);
    Assert(Classifier.Identify(new() { new() { Pid = 42, Name = "codex-x.exe" } }, custom).Kind == ActorKind.Codex, "codex 别名");
    Assert(custom.IsClientProcess("claude", "claude.exe"), "官方名照常");
});

RunTest("隔离实例：只有设了 Instance 才换系统级名字、才认假模拟器进程名", () =>
{
    string root = Temp("instance"), file = Path.Combine(root, "paths.json");
    File.WriteAllText(file, """{"TestEmulatorProcess":"fake.exe"}""");
    var normal = PathsIn(root, new());
    Assert(normal.Instance == null && normal.Scoped("X") == "X" && normal.TestEmulatorProcess == null, "默认实例不受影响");
    File.WriteAllText(file, """{"Instance":"smoke-1","TestEmulatorProcess":"fake.exe"}""");
    var isolated = PathsIn(root, new());
    Assert(isolated.Scoped("X") == "X.smoke-1" && isolated.TestEmulatorProcess == "fake.exe", "隔离实例");
    File.WriteAllText(file, """{"Instance":"带\\斜杠"}""");
    Assert(PathsIn(root, new()).Instance == null, "不能进管道名的字符不认");
});

RunTest("应用中文名走配置：没配就用包名末段", () =>
{
    string root = Temp("appnames");
    File.WriteAllText(Path.Combine(root, "paths.json"), """{"AppNames":{"com.example":"示例游戏"}}""");
    var keep = Classifier.AppNames;
    try
    {
        Classifier.AppNames = () => PathsIn(Path.Combine(root, "none"), new()).AppNames();
        Assert(Classifier.PkgName("com.example.puzzle") == "puzzle", "没配");
        Assert(AdbProtocol.Classify("shell:am start -n com.example.puzzle/.Main").ActionLabel == "启动应用", "没配就只写动作");
        Classifier.AppNames = () => PathsIn(root, new()).AppNames();
        Assert(Classifier.PkgName("COM.Example.puzzle") == "示例游戏", "按配置");
        Assert(Classifier.PkgName("com.taptap") == "TapTap", "内置通用名照常");
        string Said(string cmd) => AdbProtocol.Classify("shell:" + cmd).ActionLabel;
        Assert(Said("am start -n com.example.puzzle/.Main") == "启动应用（示例游戏）" && Said("am force-stop COM.EXAMPLE.puzzle") == "强停应用（示例游戏）",
            "经网关的命令也写上：" + Said("am start -n com.example.puzzle/.Main"));
        Assert(Said("am start -n org.other/.Main") == "启动应用" && Said("logcat -s com.example") == "读日志", "没配的、和应用无关的不变");
    }
    finally { Classifier.AppNames = keep; }
});

RunTest("没找到模拟器时说清在哪个文件里填什么；找到一个就不提", () =>
{
    string root = Temp("hint"), ld = Path.Combine(root, "ld");
    var none = PathsIn(Path.Combine(root, "app"), new());
    Assert(none.MissingEmulatorHint is { } hint && hint.Contains(Path.Combine(none.DataDir, "config.json"))
        && hint.Contains("LdPlayerDir") && hint.Contains("MuMuDir"), none.MissingEmulatorHint);
    Directory.CreateDirectory(ld);
    File.WriteAllText(Path.Combine(ld, "ldconsole.exe"), "");
    Assert(PathsIn(Path.Combine(root, "app"), new(), ld).MissingEmulatorHint == null, "找到雷电");
});

ConsolePluginChecks.Run(RunTest, dataDir);
IsolationChecks.Run(RunTest, dataDir);
HostedShellChecks.Run(RunTest, wins => MakeMgr(wins, () => DateTime.Now, out _, out _));
MultiLeaseChecks.Run(RunTest, wins => MakeMgr(wins, () => DateTime.Now, out _, out _));
VendorScreencapChecks.Run(RunTest, dataDir, wins => MakeMgr(wins, () => DateTime.Now, out _, out _), GetFreeTcpPort);

RunTest("数据接口出错或关掉，ADB 网关、占用和开关机照常", () =>
{
    var upstream = new TcpListener(IPAddress.Loopback, 0);
    upstream.Start();
    int upPort = ((IPEndPoint)upstream.LocalEndpoint).Port, gwPort = GetFreeTcpPort();
    using var served = new CancellationTokenSource();
    _ = Task.Run(async () =>   // 网关启动时还会连一下上游探端口，所以一直接着
    {
        while (!served.IsCancellationRequested)
        {
            var c = await upstream.AcceptTcpClientAsync(served.Token);
            _ = Task.Run(async () =>
            {
                using (c)
                {
                    var ns = c.GetStream();
                    if (await AdbProtocol.ReadPacketAsync(ns, served.Token) == "host:version")
                        await ns.WriteAsync(Encoding.ASCII.GetBytes("OKAY00040029"));
                }
            });
        }
    });
    string HostVersion()
    {
        using var c = new TcpClient();
        c.Connect(IPAddress.Loopback, gwPort);
        var ns = c.GetStream();
        ns.ReadTimeout = 10000;
        ns.Write(Encoding.ASCII.GetBytes("000chost:version"));
        var reply = new byte[12];
        ns.ReadExactly(reply);
        return Encoding.ASCII.GetString(reply);
    }

    var wins = new List<TargetResolver.EmuWindow> { MakeWin("ld", 0, "甲", 900) };
    var mgr = MakeMgr(wins, () => DateTime.Now, out var closed, out _);
    using var gw = new AdbGateway(new EmuConfig { EnableGateway = true, GatewayPort = gwPort, UpstreamPort = upPort }, mgr) { StartUpstreamServer = () => { } };
    gw.Start();
    string data = Temp("web-isolation");
    var api = WebApi.TryStart(data, gwPort, _ => throw new Exception("读取坏了"));
    Assert(api != null && api.Port != gwPort, "数据接口不能抢网关端口");
    string auth = "Bearer " + File.ReadAllText(Path.Combine(data, WebApi.TokenFileName));
    Assert(ConsolePluginChecks.Http(api.Port, "/emulators", auth).Status == 500, "接口出错");
    Assert(HostVersion() == "OKAY00040029", "出错后网关照常");
    api.Dispose();
    Assert(HostVersion() == "OKAY00040029", "关掉后网关照常");

    var who = MakeId(ActorKind.Codex, "codex:web", null, 4100, "Codex");
    var got = mgr.Acquire("ld:0", who, "接口关掉后领用", "web-1", "normal", false, 0);
    Assert((bool)got.GetType().GetProperty("ok")!.GetValue(got)!, "占用照常");
    var stopped = mgr.Power("ld:0", "stop", who, false);
    Assert((bool)stopped.GetType().GetProperty("ok")!.GetValue(stopped)! && closed.Contains("ld:0"), "开关机照常");
    gw.Dispose();   // 先停网关再停上游，免得它以为上游掉了去起真的 adb
    served.Cancel();
    upstream.Stop();
});

RunTest("保存设置：手写路径、未知字段和运行中手改的值都保留，只写程序改过的", () =>
{
    string path = EmuConfig.ConfigPath;
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    try
    {
        File.WriteAllText(path, """
            {
              "CacheDir": "%TEMP%\\手写缓存",
              "LockFile": "D:\\x\\emu.lock",
              "ClientProcessNames": { "claude": ["claude-x.exe"] },
              "Unknown": [1, 2.50, null],
              "IdleCloseSeconds": 600,
              "AutoClose": true
            }
            """);
        var cfg = EmuConfig.Load(new[] { "--web-port", "7001" });
        // 启动后用户又手改了文件
        File.WriteAllText(path, File.ReadAllText(path).Replace("600", "900").Replace("\"Unknown\"", "\"Later\": \"新加的\", \"Unknown\""));
        cfg.AutoClose = false;
        cfg.Save();
        using (var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path)))
        {
            var r = doc.RootElement;
            Assert(r.GetProperty("CacheDir").GetString() == "%TEMP%\\手写缓存" && r.GetProperty("LockFile").GetString() == "D:\\x\\emu.lock", "手写路径丢了");
            Assert(r.GetProperty("ClientProcessNames").GetProperty("claude")[0].GetString() == "claude-x.exe", "进程别名丢了");
            Assert(r.GetProperty("Unknown").GetRawText().Contains("2.50") && r.GetProperty("Later").GetString() == "新加的", "未知字段丢了");
            Assert(r.GetProperty("IdleCloseSeconds").GetDouble() == 900, "没改动的设置被旧值盖掉");
            Assert(!r.TryGetProperty("WebPort", out _), "命令行临时参数不该写进文件");
            Assert(!r.GetProperty("AutoClose").GetBoolean(), "改过的开关没存上");
        }
        cfg.AutoClose = true;   // 再切回启动时的值也要写进去
        cfg.Save();
        Assert(EmuConfig.Load().AutoClose, "第二次切换没存上");
        Assert(Directory.GetFiles(Path.GetDirectoryName(path)!, "config.json.*.tmp").Length == 0, "留下了临时文件");
    }
    finally { File.Delete(path); }
});

RunTest("保存设置：文件内容坏了不覆盖并记日志；换名失败不留半个文件", () =>
{
    string path = EmuConfig.ConfigPath, dir = Path.GetDirectoryName(path)!;
    Directory.CreateDirectory(dir);
    int Errors() => Directory.Exists(Log.Dir)
        ? Directory.GetFiles(Log.Dir).Sum(f => File.ReadAllLines(f).Count(l => l.Contains("保存 config.json 失败"))) : 0;
    try
    {
        foreach (string bad in new[] { "{坏的", "", "[1]", "null", "{\"GatewayPort\":\"abc\",\"CacheDir\":\"c\"}", "{\"a\":1,\"a\":2}" })
        {
            File.WriteAllText(path, bad);
            var cfg = EmuConfig.Load();
            cfg.AutoClose = false;
            int before = Errors();
            cfg.Save();
            Assert(File.ReadAllText(path) == bad, "坏文件被覆盖: " + bad);
            Assert(Errors() == before + 1, "没记日志: " + bad);
        }

        const string good = "{\"CacheDir\":\"c\"}";
        File.WriteAllText(path, good);
        var c = EmuConfig.Load();
        c.AutoClose = false;
        // 允许读、不允许删改名：写旁边成功，换名失败
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)) c.Save();
        Assert(File.ReadAllText(path) == good, "失败后原文件变了");
        Assert(Directory.GetFiles(dir, "config.json.*.tmp").Length == 0, "失败后留下了临时文件");
        c.Save();
        Assert(!EmuConfig.Load().AutoClose, "失败后重存应带上改动");
    }
    finally { File.Delete(path); }
});

// ===== 远程与桌面工具的模拟输入、启动时的 adb 端口 =====

(DeviceManager Mgr, TargetResolver.EmuWindow Win) InputFixture(Func<DateTime> clock)
{
    var win = MakeWin("ld", 7, "雷电 7", 40008);
    var mgr = MakeMgr(new() { win }, clock, out _, out _);
    mgr.WindowOfOverride = _ => win;
    mgr.InScreenArea = (_, _, _) => true;
    mgr.ExactForeground = _ => true;
    return (mgr, win);
}

RunTest("远程在场：模拟点击和按键按本人操作暂停 AI、弹申请、清掉倒计时", () =>
{
    foreach (bool keyboard in new[] { false, true })
    {
        var now = new DateTime(2026, 12, 23, 10, 0, 0);
        var (mgr, win) = InputFixture(() => now);
        var ai = MakeId(ActorKind.Codex, "codex:remote", null, 3201);
        mgr.SweepIdle();
        now = now.AddSeconds(250);
        mgr.SweepIdle();
        Assert(mgr.SnapshotForUi().Single().State.AutoCloseDeadline != null, "fixture 应进入倒计时");
        mgr.RemoteScanEnd(mgr.RemoteScanBegin(), present: true);   // 倒计时里才连上来

        mgr.OnInjectedInput(win.Hwnd, new Native.POINT(10, 10), keyboard);
        var snap = mgr.SnapshotForUi().Single();
        Assert(snap.HumanPauseSeconds == 30 && snap.State.AutoCloseDeadline == null && snap.State.LastAnyActivityAt == now, "应按本人操作处理");
        Assert(!snap.DesktopTool, "远程在场时不算桌面工具");
        var blocked = mgr.AuthorizeAdb(ai, "ld:7", AccessClass.ForegroundWrite, "点屏幕");
        Assert(!blocked.Allowed && blocked.RejectReason.Contains("AI 申请使用"), blocked.RejectReason);
    }
});

RunTest("远程刚连上还没扫到：点击先挂起，扫描开始在点击之前的那一轮不下结论", () =>
{
    var now = new DateTime(2026, 12, 23, 10, 10, 0);
    var (mgr, win) = InputFixture(() => now);
    int wanted = 0;
    mgr.RemoteScanWanted = () => wanted++;

    long stale = mgr.RemoteScanBegin();
    mgr.OnInjectedInput(win.Hwnd, new Native.POINT(10, 10), false);
    Assert(wanted == 1, "应马上叫观测器补扫");
    mgr.RemoteScanEnd(stale, present: false);
    Assert(!mgr.RecentEvents.Any() && mgr.SnapshotForUi().Single().HumanPauseSeconds == 0, "旧的一轮不能定性");

    mgr.RemoteScanEnd(mgr.RemoteScanBegin(), present: true);
    var snap = mgr.SnapshotForUi().Single();
    Assert(snap.HumanPauseSeconds == 30 && !snap.DesktopTool && !mgr.RecentEvents.Any(), "扫到远程后按本人处理，不记成桌面工具");
});

RunTest("没有远程程序：模拟点击只记录和提示，不暂停 AI、不改占用，也不会被当成空闲关机", () =>
{
    var now = new DateTime(2026, 12, 23, 10, 20, 0);
    var (mgr, win) = InputFixture(() => now);
    var closed = new List<string>();
    mgr.PowerStopHandler = (k, _, _) => { closed.Add(k); return null; };
    var ai = MakeId(ActorKind.Codex, "codex:desk", null, 3202);
    var auth = mgr.AuthorizeAdb(ai, "ld:7", AccessClass.ForegroundWrite, "点屏幕");
    mgr.EndAdbCall("ld:7", AccessClass.ForegroundWrite, auth.LeaseToken, "点屏幕");
    var holder = mgr.SnapshotForUi().Single().State.Foreground;
    var usedAt = holder.LastActivityAt;

    void Click()
    {
        mgr.OnInjectedInput(win.Hwnd, new Native.POINT(10, 10), false);
        mgr.RemoteScanEnd(mgr.RemoteScanBegin(), present: false);
    }
    now = now.AddMinutes(8);
    Click();
    var snap = mgr.SnapshotForUi().Single();
    Assert(snap.HumanPauseSeconds == 0 && snap.State.Consent == null, "不能暂停 AI");
    Assert(ReferenceEquals(snap.State.Foreground, holder) && holder.LastActivityAt == usedAt, "占用归属和持有者活动时间不能动");
    Assert(snap.DesktopTool && snap.State.LastAnyActivityAt == now, "要提示并刷新活动时间");
    Assert(mgr.RecentEvents.Count(e => e.Who == "桌面工具") == 1, "最近记录要有一笔");
    var bar = new OverlayRenderer(mgr).ComputeVisualForTest(snap, now, out _, out _).Bar;
    Assert(bar.Detail.Contains("桌面工具在点") && bar.State == "占用中", $"有人占着时气泡要看得出：{bar.State} {bar.Detail}");
    Assert(mgr.AuthorizeAdb(ai, "ld:7", AccessClass.ForegroundWrite, "点屏幕") is { Allowed: true } again, "持有者照常操作");

    now = now.AddSeconds(5);
    Click();
    Assert(mgr.RecentEvents.Count(e => e.Who == "桌面工具") == 1, "一分钟内不重复记");
    now = now.AddSeconds(60);
    Click();
    Assert(mgr.RecentEvents.Count(e => e.Who == "桌面工具") == 2, "过了节流时间再记");
    now = now.AddSeconds(11);
    Assert(!mgr.SnapshotForUi().Single().DesktopTool, "提示过一会儿收掉");

    // 空闲设备：气泡单独提示；一直有点击就不关机
    mgr.ForceRelease("ld:7");
    mgr.SweepIdle();
    Click();
    bar = new OverlayRenderer(mgr).ComputeVisualForTest(mgr.SnapshotForUi().Single(), now, out _, out _).Bar;
    Assert(bar.Headline == "桌面工具在点", "空闲时气泡要提示：" + bar.Headline);
    for (int i = 0; i < 4; i++)
    {
        now = now.AddSeconds(200);
        Click();
        mgr.SweepIdle();
        Thread.Sleep(20);
    }
    Assert(closed.Count == 0, "桌面工具还在点，不能关机");
});

RunTest("模拟输入：画面外、把窗口点到前台那一下、修饰键和输入法的字都不算", () =>
{
    var now = new DateTime(2026, 12, 23, 10, 30, 0);
    var (mgr, win) = InputFixture(() => now);
    mgr.InScreenArea = (_, _, _) => false;
    mgr.ExactForeground = _ => false;
    mgr.RemoteScanEnd(0, present: true);
    mgr.OnInjectedInput(win.Hwnd, new Native.POINT(10, 10), false);
    mgr.OnInjectedInput(win.Hwnd, default, true);
    mgr.RemoteScanEnd(0, present: false);
    mgr.OnInjectedInput(win.Hwnd, new Native.POINT(10, 10), false);
    mgr.RemoteScanEnd(mgr.RemoteScanBegin(), present: false);
    Assert(mgr.SnapshotForUi().Single() is { HumanPauseSeconds: 0, DesktopTool: false } && !mgr.RecentEvents.Any(), "画面外不算");

    // 只建窗口句柄，不显示、不发任何输入
    using var emu = new System.Windows.Forms.Form();
    using var other = new System.Windows.Forms.Form();
    var hook = new InputHook();
    var got = new List<string>();
    hook.Injected = (_, _, kb) => got.Add(kb ? "injected-key" : "injected-mouse");
    hook.Real = (_, _, kb) => got.Add(kb ? "real-key" : "real-mouse");
    foreach (bool injected in new[] { true, false })
    {
        got.Clear();
        string from = injected ? "injected" : "real";
        hook.Down(0x201, emu.Handle, default, other.Handle, injected);
        hook.Up(injected);
        Assert(got.Count == 0, from + "：激活窗口的那一下不算");
        hook.Down(0x20A, emu.Handle, default, other.Handle, injected);
        hook.Down(0x201, emu.Handle, default, emu.Handle, injected);
        hook.Up(injected);
        Assert(got.SequenceEqual(new[] { from + "-mouse", from + "-mouse", from + "-mouse" }), from + "：滚轮、按下、松开：" + string.Join(",", got));
        got.Clear();
        foreach (uint vk in new uint[] { 0x10, 0x11, 0x12, 0xA2, 0x5B, 0xE7 }) hook.Key(0x100, vk, false, emu.Handle, injected);
        hook.Key(0x104, 0x09, false, emu.Handle, injected);   // Alt+Tab
        hook.Key(0x100, 0x44, true, emu.Handle, injected);    // Win+D
        Assert(got.Count == 0, from + "：修饰键、组合键、输入法的字不算");
        hook.Key(0x100, 0x41, false, emu.Handle, injected);
        Assert(got.SequenceEqual(new[] { from + "-key" }), from + "：普通按键算");
    }
});

RunTest("以输入法方式发来的字：远程在场算本人打字，不在场不理", () =>
{
    var now = new DateTime(2026, 12, 23, 10, 40, 0);
    var (mgr, win) = InputFixture(() => now);
    int text = 0, typed = 0;
    var hook = new InputHook { InjectedText = h => { text++; mgr.OnInjectedText(h); }, Injected = (_, _, _) => typed++, Real = (_, _, _) => typed++ };
    hook.Key(0x100, 0xE7, false, win.Hwnd, injected: true);
    Assert(text == 1 && typed == 0 && mgr.SnapshotForUi().Single().HumanPauseSeconds == 0, "不在场时不算");
    mgr.RemoteScanEnd(mgr.RemoteScanBegin(), present: true);
    hook.Key(0x100, 0xE7, false, win.Hwnd, injected: true);
    Assert(mgr.SnapshotForUi().Single().HumanPauseSeconds == 30, "在场时算本人打字");
    hook.Key(0x100, 0xE7, false, win.Hwnd, injected: false);
    hook.Key(0x101, 0xE7, false, win.Hwnd, injected: true);
    Assert(text == 2 && typed == 0, "真键盘的和松开的不报");
});

RunTest("远程程序识别：RustDesk 只认受控会话，其他按配置的进程名，写了 Args 的再看命令行", () =>
{
    string root = Temp("remote-names");
    var install = Path.Combine(root, "EmuWarden");
    Directory.CreateDirectory(install);
    var env = new Dictionary<string, string> { ["EMUWARDEN_DATA_DIR"] = Path.Combine(root, "data") };
    var none = PathsIn(install, env);
    Func<string> unread = () => throw new Exception("不该读命令行");
    Assert(!none.IsRemoteProcess("remote-helper.exe", unread), "默认不带别的程序");
    File.WriteAllText(Path.Combine(install, "paths.json"), """
        { "RemoteProcessNames": ["remote-helper.exe", "OtherDesk", "RustDesk.exe",
          { "Name": "encoder.exe", "Args": "capture=screen" }, { "Name": "broken.exe" }, { "Name": "broken.exe", "Args": "" }] }
        """);
    var set = PathsIn(install, env);
    Assert(set.IsRemoteProcess("Remote-Helper.exe", unread) && set.IsRemoteProcess("otherdesk.exe", unread) &&
           !set.IsRemoteProcess("notepad.exe", unread), "按进程名匹配");
    Assert(set.IsRemoteProcess("Encoder.exe", () => "encoder -i Capture=Screen:1"), "进程名和命令行都对上才算");
    Assert(!set.IsRemoteProcess("encoder.exe", () => "encoder -i movie.mp4") && !set.IsRemoteProcess("encoder.exe", () => null),
           "命令行对不上或读不到不算");
    Assert(!set.IsRemoteProcess("broken.exe", () => "broken.exe"), "Args 没写好的不放宽成只看进程名");

    var session = ProcessObserver.RemoteOf("RustDesk.exe", () => "RustDesk.exe --cm", set.IsRemoteProcess);
    var service = ProcessObserver.RemoteOf("RustDesk.exe", () => "RustDesk.exe --service", set.IsRemoteProcess);
    var helper = ProcessObserver.RemoteOf("remote-helper.exe", unread, set.IsRemoteProcess);
    Assert(session && !service, "RustDesk 保持 --cm 判定");
    Assert(helper, "配置的程序算在场");
});

AdbPortSetup Ports(Dictionary<(string, EnvironmentVariableTarget), string> env, ListenRow[] rows = null,
                   string name = null, string cmd = null) => new()
{
    ReadEnv = (n, scope) => env.GetValueOrDefault((n, scope)),
    Listeners = () => rows ?? Array.Empty<ListenRow>(),
    NameOf = _ => name,
    CmdLineOf = _ => cmd,
};

AdbGateway PortGateway(DeviceManager mgr, AdbPortSetup ports, int gwPort, int upPort)
{
    var gw = new AdbGateway(new EmuConfig { EnableGateway = true, GatewayPort = gwPort, UpstreamPort = upPort }, mgr) { PortSetup = ports };
    gw.StartUpstreamServer = () => { };
    gw.Reconnect.Run = (_, _, _) => (0, "");
    gw.Start();
    Assert(gw.IsListening, gw.LastError);
    return gw;
}

(string Status, string Body) Ask(int port, string service)
{
    using var c = new TcpClient();
    c.Connect(IPAddress.Loopback, port);
    var ns = c.GetStream();
    ns.ReadTimeout = 10000;
    AdbProtocol.WritePacketAsync(ns, service, CancellationToken.None).GetAwaiter().GetResult();
    string st = AdbProtocol.ReadStatusAsync(ns, CancellationToken.None).GetAwaiter().GetResult();
    return (st, AdbProtocol.ReadPacketAsync(ns, CancellationToken.None).GetAwaiter().GetResult());
}

RunTest("环境变量指向另一端口：原 adb 服务请走，网关在那里照样门禁", () =>
{
    using var upstream = new FakeAdb(obeysKill: false);
    using var old = new FakeAdb();
    int gwPort = GetFreeTcpPort();
    var mgr = MakeMgr(new() { MakeWin("ld", 0, "雷电 0", 45001) }, () => DateTime.Now, out _, out _);
    var env = new Dictionary<(string, EnvironmentVariableTarget), string>
    {
        [("ANDROID_ADB_SERVER_PORT", EnvironmentVariableTarget.User)] = old.Port.ToString(),
    };
    using var gw = PortGateway(mgr, Ports(env, new[] { new ListenRow(0x0100007F, old.Port, 4321) }, "adb.exe"), gwPort, upstream.Port);
    Assert(old.Stopped && old.Requests.Contains("host:kill"), "原 adb 服务应请走");
    Assert(gw.ExtraPorts.SequenceEqual(new[] { old.Port }) && gw.Warnings.Count == 0, string.Join(";", gw.Warnings));
    Assert(Ask(old.Port, "host:version") == ("OKAY", "0029"), "经额外端口转发到上游");
    Assert(Ask(old.Port, "host:kill") is { Status: "FAIL" } k && k.Body.Contains("kill-server"), "额外端口也不许杀服务");

    Assert(mgr.ToggleHumanHold("ld:0"), "人工接管");
    using (var client = new TcpClient())
    {
        client.Connect(IPAddress.Loopback, old.Port);
        var ns = client.GetStream();
        ns.ReadTimeout = 10000;
        AdbProtocol.WritePacketAsync(ns, "host:transport-any", CancellationToken.None).GetAwaiter().GetResult();
        Assert(AdbProtocol.ReadStatusAsync(ns, CancellationToken.None).GetAwaiter().GetResult() == "OKAY", "transport ok");
        AdbProtocol.WritePacketAsync(ns, "shell:input tap 1 2", CancellationToken.None).GetAwaiter().GetResult();
        Assert(AdbProtocol.ReadStatusAsync(ns, CancellationToken.None).GetAwaiter().GetResult() == "FAIL", "额外端口上的写入也要被拦");
    }
    Assert(!upstream.Requests.Any(r => r.StartsWith("shell:")), "被拦的命令不能到上游");
    var status = System.Text.Json.JsonSerializer.SerializeToElement(mgr.Status());
    Assert(status.GetProperty("extra_gateway_ports")[0].GetInt32() == old.Port &&
           status.GetProperty("api_version").GetInt32() == 1, "状态接口只增字段");
    gw.Dispose();
    Assert(SpinWait.SpinUntil(() => !AdbPortSetup.Occupied(IPAddress.Loopback, old.Port), TimeSpan.FromSeconds(5)), "退出时放开额外端口");
});

RunTest("接不了的设置：非本机、IPv6、上游端口、看不懂、被别的程序占着，只提示不强占", () =>
{
    using var upstream = new FakeAdb(obeysKill: false);
    using var web = new FakeAdb(adb: false);
    foreach (var (name, value, expect) in new[]
    {
        ("ADB_SERVER_SOCKET", "tcp:192.0.2.10:5037", "不是本机"),
        ("ANDROID_ADB_SERVER_ADDRESS", "build-box", "不是本机"),
        ("ADB_SERVER_SOCKET", "tcp:[::1]:5038", "IPv6"),
        ("ADB_SERVER_SOCKET", "localfilesystem:/x", "认得"),
        ("ANDROID_ADB_SERVER_PORT", "abc", "看不懂"),
        ("ANDROID_ADB_SERVER_PORT", upstream.Port.ToString(), "内部端口"),
        ("ADB_SERVER_SOCKET", "tcp:localhost:" + web.Port, "别的程序占着"),
    })
    {
        var env = new Dictionary<(string, EnvironmentVariableTarget), string> { [(name, EnvironmentVariableTarget.Process)] = value };
        var mgr = MakeMgr(new(), () => DateTime.Now, out _, out _);
        using var gw = PortGateway(mgr, Ports(env), GetFreeTcpPort(), upstream.Port);
        Assert(gw.ExtraPorts.Length == 0, value + "：不该额外监听");
        Assert(gw.Warnings.Count == 1 && gw.Warnings[0].Contains(expect) && gw.Warnings[0].Contains(value), $"{value}：{string.Join(";", gw.Warnings)}");
        Assert(mgr.AdbPortWarnings.SequenceEqual(gw.Warnings), "状态里要带提示");
    }
    Assert(!web.Stopped, "别的程序不能动");

    // 那头回 adb 协议，但听着端口的是隧道程序：真正的 adb 在别的机器上，不能去结束它
    using var tunnel = new FakeAdb();
    var via = new Dictionary<(string, EnvironmentVariableTarget), string>
        { [("ANDROID_ADB_SERVER_PORT", EnvironmentVariableTarget.User)] = tunnel.Port.ToString() };
    var mgr2 = MakeMgr(new(), () => DateTime.Now, out _, out _);
    using var gw2 = PortGateway(mgr2, Ports(via, new[] { new ListenRow(0x0100007F, tunnel.Port, 4322) }, "ssh.exe"), GetFreeTcpPort(), upstream.Port);
    Assert(!tunnel.Stopped && !tunnel.Requests.Contains("host:kill"), "隧道那头的 adb 服务不能结束");
    Assert(gw2.ExtraPorts.Length == 0 && gw2.Warnings.Count == 1 && gw2.Warnings[0].Contains("别的程序占着"), string.Join(";", gw2.Warnings));
});

RunTest("adb 变量的取法：SOCKET 优先，三级都读，指向网关自己不提示", () =>
{
    var process = EnvironmentVariableTarget.Process;
    var user = EnvironmentVariableTarget.User;
    var machine = EnvironmentVariableTarget.Machine;
    var found = Ports(new()
    {
        [("ADB_SERVER_SOCKET", process)] = "tcp:5101",
        [("ANDROID_ADB_SERVER_PORT", process)] = "5999",
        [("ANDROID_ADB_SERVER_PORT", user)] = "5102",
        [("ANDROID_ADB_SERVER_PORT", machine)] = "5103",
        [("ANDROID_ADB_SERVER_ADDRESS", machine)] = "127.0.0.1",
    }).Targets();
    Assert(found.Select(t => t.Port).SequenceEqual(new[] { 5101, 5102, 5103 }) && found.All(t => t.Problem == null), string.Join(",", found));

    using var upstream = new FakeAdb(obeysKill: false);
    int gwPort = GetFreeTcpPort();
    var mgr = MakeMgr(new(), () => DateTime.Now, out _, out _);
    using var gw = PortGateway(mgr, Ports(new() { [("ANDROID_ADB_SERVER_PORT", user)] = gwPort.ToString() }), gwPort, upstream.Port);
    Assert(gw.ExtraPorts.Length == 0 && gw.Warnings.Count == 0, "指向网关本身不用管");
});

RunTest("别的端口上已有 adb 服务：只提示，不结束；命令行写了端口就不探别的", () =>
{
    using var upstream = new FakeAdb(obeysKill: false);
    using var foreign = new FakeAdb();
    using var forwarded = new FakeAdb();
    int gwPort = GetFreeTcpPort();
    uint loopback = 0x0100007f;
    ListenRow[] rows = [new(loopback, foreign.Port, 7001), new(loopback, forwarded.Port, 7001), new(loopback, upstream.Port, 7002)];
    var mgr = MakeMgr(new(), () => DateTime.Now, out _, out _);
    using (var gw = PortGateway(mgr, Ports(new(), rows, "adb.exe", $"adb -L tcp:{foreign.Port} fork-server server --reply-fd 4"), gwPort, upstream.Port))
        Assert(gw.Warnings.Count == 1 && gw.Warnings[0].Contains($"端口 {foreign.Port} "), string.Join(";", gw.Warnings));
    Assert(!foreign.Stopped && !foreign.Requests.Contains("host:kill"), "不能结束别人的 adb 服务");
    Assert(forwarded.Requests.Count == 0, "转发端口不该被探");

    using var quiet = PortGateway(mgr, Ports(new(), rows, "emulator.exe"), GetFreeTcpPort(), upstream.Port);
    Assert(quiet.Warnings.Count == 0, "不是 adb 的进程不探不提示");
});

RunTest("管家自己拉起和直连上游 adb 时去掉端口变量", () =>
{
    var psi = new System.Diagnostics.ProcessStartInfo("adb.exe");
    foreach (var name in AdbPortSetup.Variables) psi.Environment[name] = "x";
    AdbPortSetup.Scrub(psi);
    Assert(!AdbPortSetup.Variables.Any(psi.Environment.ContainsKey), "变量应去掉");
    var mgr = MakeMgr(new(), () => DateTime.Now, out _, out _);
    using var gw = new AdbGateway(new EmuConfig { EnableGateway = false, UpstreamPort = 25001 }, mgr);
    var start = gw.UpstreamStartInfo("adb.exe");
    Assert(start.Arguments == "-P 25001 start-server" && !AdbPortSetup.Variables.Any(start.Environment.ContainsKey), "拉起上游不受环境变量影响");
});

// ===== 全局快捷键、拖窗口、同意立刻生效 =====

RunTest("全局快捷键不算打字：被登记的不算、没登记的照算、PrtSc 不算、普通字母数字不查", () =>
{
    // 只建窗口句柄，不显示、不发任何输入
    using var emu = new System.Windows.Forms.Form();
    using var other = new System.Windows.Forms.Form();
    const uint ctrlAlt = InputHook.MOD_CONTROL | InputHook.MOD_ALT;
    foreach (bool injected in new[] { true, false })
    {
        var asked = new List<(uint Mods, uint Vk)>();
        int typed = 0;
        var hook = new InputHook
        {
            Injected = (_, _, _) => typed++,
            Real = (_, _, _) => typed++,
            HotkeyTaken = (m, vk) => { asked.Add((m, vk)); return vk == 0x70 || (m == ctrlAlt && vk == 0x41); },
        };
        void Press(uint vk, uint mods, IntPtr foreground, int expect, string what)
        {
            typed = 0;
            hook.Key(0x100, vk, false, foreground, injected, mods);
            Assert(typed == expect, (injected ? "模拟：" : "真键盘：") + what);
        }

        Press(0x70, 0, emu.Handle, 0, "被占用的 F1 不算");
        Press(0x71, 0, emu.Handle, 1, "没被占用的 F2 照算");
        Press(0x41, ctrlAlt, emu.Handle, 0, "被占用的 Ctrl+Alt+A 不算");
        Press(0x41, InputHook.MOD_CONTROL, emu.Handle, 1, "修饰键对不上照算");
        asked.Clear();
        Press(0x2C, 0, emu.Handle, 0, "PrtSc 不算");
        foreach (uint vk in new uint[] { 0x41, 0x31, 0x61 }) Press(vk, InputHook.MOD_SHIFT, emu.Handle, 1, "字母数字照算");
        Assert(asked.Count == 0, "PrtSc 和不带 Ctrl/Alt 的字母数字不用查");

        hook.IsWatchedRoot = h => h == emu.Handle;
        Press(0x70, 0, other.Handle, 1, "前台不是模拟器：交给后面判断");
        Assert(asked.Count == 0, "前台不是模拟器时不查");
        Press(0x70, 0, emu.Handle, 0, "前台是模拟器时照查");
    }
});

RunTest("拖窗口不算：按住期间窗口挪了位置，重报和松开都不算；没挪照算", () =>
{
    using var emu = new System.Windows.Forms.Form();
    _ = emu.Handle;
    foreach (bool injected in new[] { true, false })
    {
        int got = 0;
        var hook = new InputHook { Injected = (_, _, _) => got++, Real = (_, _, _) => got++ };
        string from = injected ? "模拟" : "真鼠标";

        hook.Down(0x201, emu.Handle, default, emu.Handle, injected);
        hook.HeldTick(true, injected);
        hook.Up(injected);
        Assert(got == 3, from + "：窗口没动时长按照旧重报");

        got = 0;
        hook.Down(0x201, emu.Handle, default, emu.Handle, injected);
        emu.Location = new System.Drawing.Point(emu.Left + 40, emu.Top + 30);
        hook.HeldTick(true, injected);
        hook.Up(injected);
        Assert(got == 1, from + "：挪了窗口后按住不再重报（只有按下那一次）");

        got = 0;
        hook.Down(0x201, emu.Handle, default, emu.Handle, injected);
        emu.Width += 50;
        hook.Up(injected);
        Assert(got == 1, from + "：改了大小后松开不算");
    }
});

RunTest("人工暂停从无到有时记一行日志，写明起因，续按不重复记", () =>
{
    var now = new DateTime(2026, 12, 23, 22, 0, 0);
    var (mgr, win) = InputFixture(() => now);
    int Lines(string text) => Directory.Exists(Log.Dir)
        ? Directory.GetFiles(Log.Dir).Sum(f => File.ReadAllLines(f).Count(l => l.Contains(text))) : 0;
    const string byKey = "人工暂停 ld:7：起因是按键", byClick = "人工暂停 ld:7：起因是点画面";
    int keys = Lines(byKey), clicks = Lines(byClick);
    mgr.OnHumanInput(win.Hwnd, default, true);
    mgr.OnHumanInput(win.Hwnd, new Native.POINT(10, 10), false);
    Assert(Lines(byKey) == keys + 1 && Lines(byClick) == clicks, "暂停中再点不再记");
    now = now.AddSeconds(31);
    mgr.OnHumanInput(win.Hwnd, new Native.POINT(10, 10), false);
    Assert(Lines(byClick) == clicks + 1, "暂停结束后再动手要记，起因是点画面");
});

// 经真实网关连接验证：假上游 + 人工暂停中的雷电 7
void WithPausedGateway(Action<DeviceManager, FakeAdb, int, Action<int>> body)
{
    var now = new DateTime(2026, 12, 23, 22, 10, 0);
    var (mgr, win) = InputFixture(() => now);
    mgr.StampOf = pid => new ProcessStamp(pid, 1);   // 同进程的测试客户端按 (pid, 1) 记
    using var upstream = new FakeAdb(obeysKill: false);
    int gwPort = GetFreeTcpPort();
    using var gw = PortGateway(mgr, Ports(new()), gwPort, upstream.Port);
    mgr.OnHumanInput(win.Hwnd, new Native.POINT(10, 10), false);
    body(mgr, upstream, gwPort, seconds =>
    {
        now = now.AddSeconds(seconds);
        if (seconds > 100) mgr.OnHumanInput(win.Hwnd, new Native.POINT(10, 10), false);   // 冷却过了、用户又在操作
    });
}

(TcpClient Client, Task<string> Status) Send(int port, string service)
{
    var client = new TcpClient();
    client.Connect(IPAddress.Loopback, port);
    var ns = client.GetStream();
    AdbProtocol.WritePacketAsync(ns, "host:transport-any", CancellationToken.None).GetAwaiter().GetResult();
    Assert(AdbProtocol.ReadStatusAsync(ns, CancellationToken.None).GetAwaiter().GetResult() == "OKAY", "transport-any ok");
    AdbProtocol.WritePacketAsync(ns, service, CancellationToken.None).GetAwaiter().GetResult();
    return (client, Task.Run(() => AdbProtocol.ReadStatusAsync(ns, CancellationToken.None)));
}

PendingConsent ConsentOf(DeviceManager mgr) => mgr.SnapshotForUi().FirstOrDefault(s => s.State.DeviceKey == "ld:7")?.State.Consent;
void Until(Func<bool> cond, string what) => Assert(SpinWait.SpinUntil(cond, 5000), what);
bool Reached(FakeAdb upstream, string prefix) { lock (upstream.Requests) return upstream.Requests.Any(r => r.StartsWith(prefix)); }

RunTest("网关：写入命令挂着等用户，同意立刻放行并执行原命令（shell 和设备范围 host 命令）", () =>
{
    foreach (string service in new[] { "shell:input tap 1 2", "host:disconnect:127.0.0.1:1" })
        WithPausedGateway((mgr, upstream, port, _) =>
        {
            var (client, status) = Send(port, service);
            using var __ = client;
            Until(() => ConsentOf(mgr) is { Waiters: 1 }, "应挂着等用户");
            Assert(!status.Wait(300) && !Reached(upstream, service), "出结果前不回包、不放行");
            Assert(mgr.GrantHumanConsent("ld:7"), "grant");
            Assert(status.Wait(3000) && status.Result == "OKAY", "同意后应放行");
            Until(() => Reached(upstream, service), "原命令要到上游");
        });
});

RunTest("网关：拒绝和到点都回原来的失败说明，不再弹新申请，命令不到上游", () =>
{
    foreach (bool deny in new[] { true, false })
        WithPausedGateway((mgr, upstream, port, advance) =>
        {
            var (client, status) = Send(port, "shell:input tap 1 2");
            using var __ = client;
            Until(() => ConsentOf(mgr) != null, "应挂着等用户");
            if (deny) Assert(mgr.DenyHumanConsent("ld:7"), "deny");
            else advance(11);
            Assert(status.Wait(3000) && status.Result == "FAIL", "应回失败");
            string reason = AdbProtocol.ReadPacketAsync(client.GetStream(), CancellationToken.None).GetAwaiter().GetResult();
            Assert(reason.Contains("AI 前台暂停中") && !reason.Contains("申请") && !reason.Contains("不点就"), reason);
            Assert(ConsentOf(mgr) == null && !Reached(upstream, "shell:"), "不能再弹，也不能执行");
        });
});

RunTest("网关：等的时候对方断开，申请撤掉；下一条命令可以马上重新申请", () =>
{
    WithPausedGateway((mgr, upstream, port, _) =>
    {
        var (client, _) = Send(port, "shell:input tap 1 2");
        Until(() => ConsentOf(mgr) != null, "应挂着等用户");
        client.Close();
        Until(() => ConsentOf(mgr) == null, "断开后申请应撤掉");
        Assert(!mgr.GrantHumanConsent("ld:7") && !Reached(upstream, "shell:"), "没东西可同意，命令不执行");
        var (again, _) = Send(port, "shell:input tap 1 2");
        using var __ = again;
        Until(() => ConsentOf(mgr) != null, "撤掉不进冷却");
    });
});

RunTest("网关：两条命令同时在等，最后一条走了才撤；同意则两条都放行", () =>
{
    WithPausedGateway((mgr, upstream, port, _) =>
    {
        var (first, _) = Send(port, "shell:input tap 1 2");
        Until(() => ConsentOf(mgr) is { Waiters: 1 }, "第一条在等");
        var (second, _) = Send(port, "shell:input tap 3 4");
        Until(() => ConsentOf(mgr) is { Waiters: 2 }, "第二条并进同一个申请");
        var consent = ConsentOf(mgr);
        first.Close();
        Until(() => consent.Waiters == 1, "第一条走了");
        Assert(ReferenceEquals(ConsentOf(mgr), consent), "还有人在等，申请要留着");
        second.Close();
        Until(() => ConsentOf(mgr) == null, "最后一条走了才撤");
    });
    WithPausedGateway((mgr, upstream, port, _) =>
    {
        var a = Send(port, "shell:input tap 1 2");
        var b = Send(port, "shell:input tap 3 4");
        using var c1 = a.Client;
        using var c2 = b.Client;
        Until(() => ConsentOf(mgr) is { Waiters: 2 }, "两条都在等");
        mgr.GrantHumanConsent("ld:7");
        Assert(a.Status.Wait(3000) && a.Status.Result == "OKAY" && b.Status.Wait(3000) && b.Status.Result == "OKAY", "两条都放行");
    });
});

RunTest("网关：sync 推送同样挂着等；同意后整个文件推上去，中途断开（数据还没读）也能撤掉申请", () =>
{
    void Push(NetworkStream ns)
    {
        WriteSyncFrame(ns, "SEND", "/sdcard/a,33206");
        var data = new byte[8 + 4096];
        Encoding.ASCII.GetBytes("DATA").CopyTo(data, 0);
        BitConverter.TryWriteBytes(data.AsSpan(4, 4), 4096u);
        ns.Write(data);
        ns.Write(Encoding.ASCII.GetBytes("DONE\0\0\0\0"));
        ns.Flush();
    }
    long Received(FakeAdb upstream) { lock (upstream.SyncData) return upstream.SyncData.Length; }

    WithPausedGateway((mgr, upstream, port, _) =>
    {
        using var client = new TcpClient();
        var ns = OpenSync(client, port);
        Push(ns);
        Until(() => ConsentOf(mgr) != null, "应挂着等用户");
        var status = Task.Run(() => ReadSyncStatus(ns));
        Assert(!status.Wait(300) && Received(upstream) == 0, "出结果前文件不能到上游");
        mgr.GrantHumanConsent("ld:7");
        Assert(status.Wait(3000) && status.Result == "OKAY", "同意后应推成功");
        Assert(Received(upstream) > 4096, "文件要到上游：" + Received(upstream));
    });
    WithPausedGateway((mgr, upstream, port, _) =>
    {
        var client = new TcpClient();
        Push(OpenSync(client, port));
        Until(() => ConsentOf(mgr) != null, "应挂着等用户");
        client.Close();
        Until(() => ConsentOf(mgr) == null, "断开后申请应撤掉");
        Assert(Received(upstream) == 0, "文件不能到上游");
    });
});

RunTest("领用：人工暂停时挂着等，同意就领到；拒绝返回 paused；调用方进程没了撤掉申请", () =>
{
    foreach (string outcome in new[] { "grant", "deny", "gone" })
    {
        var now = new DateTime(2026, 12, 23, 22, 20, 0);
        var (mgr, win) = InputFixture(() => now);
        bool alive = true;
        mgr.StampOf = pid => pid == 5555 && !alive ? new ProcessStamp(pid, 9) : new ProcessStamp(pid, 1000 + pid);
        var who = new ClientIdentity
        {
            Kind = ActorKind.Codex,
            ActorKey = "codex:lease",
            DisplayName = "Codex",
            ClientStamp = new ProcessStamp(5555, 6555),
            OwnerStamp = new ProcessStamp(3301, 4301),
        };
        mgr.OnHumanInput(win.Hwnd, new Native.POINT(10, 10), false);
        var got = Task.Run(() => System.Text.Json.JsonSerializer.SerializeToElement(
            mgr.Acquire("ld:7", who, "测试领用", "c-1", "normal", false, 0)));
        Until(() => ConsentOf(mgr) is { Waiters: 1 }, "应挂着等用户");
        Assert(!got.Wait(300), "wait_seconds=0 也要等用户回应");
        if (outcome == "grant") mgr.GrantHumanConsent("ld:7");
        else if (outcome == "deny") mgr.DenyHumanConsent("ld:7");
        else alive = false;
        Assert(got.Wait(3000), outcome + "：没返回");
        string state = got.Result.GetProperty("state").GetString();
        if (outcome == "grant") Assert(state == "acquired", "同意就领到：" + state);
        else
        {
            Assert(ConsentOf(mgr) == null, outcome + "：申请要撤掉");
            Assert(mgr.SnapshotForUi().Single().State.Foreground == null, "不能领到");
            if (outcome == "deny")
                Assert(state == "paused" && !got.Result.GetProperty("reason").GetString().Contains("申请"), got.Result.ToString());
        }
    }
});

Console.WriteLine($"\nSummary: {passed} passed, {failed} failed.");
try { Directory.Delete(sandbox, true); } catch { }
return failed == 0 ? 0 : 1;

static int GetFreeTcpPort()
{
    var l = new TcpListener(IPAddress.Loopback, 0);
    l.Start();
    int p = ((IPEndPoint)l.LocalEndpoint).Port;
    l.Stop();
    return p;
}

sealed class DummyLock : IDisposable { public void Dispose() { } }

static class TaskFixture
{
    public static void Create(string path)
    {
        const string sql = """
            CREATE TABLE processes(pid INTEGER,started_at TEXT,task TEXT);
            CREATE TABLE tasks(id TEXT,parent TEXT,parent_name TEXT,name TEXT,client TEXT);
            CREATE TABLE sessions(task TEXT,session_id TEXT);
            INSERT INTO sessions VALUES('near','thread-1');
            INSERT INTO processes VALUES(101,'134421681325025102','near'),(102,'134421681325025097','far');
            INSERT INTO tasks VALUES('near','abc','主窗口','具体任务','codex'),
                                    ('far','def','其他窗口','同名任务','claude');
            """;
        int rc = sqlite3_open16(path, out var db);
        try
        {
            if (rc != 0 || sqlite3_exec(db, sql, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero) != 0)
                throw new Exception("无法创建测试数据库");
        }
        finally { sqlite3_close(db); }
    }

    [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_open16([MarshalAs(UnmanagedType.LPWStr)] string path, out IntPtr db);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_exec(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, IntPtr callback, IntPtr data, IntPtr error);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_close(IntPtr db);
}
