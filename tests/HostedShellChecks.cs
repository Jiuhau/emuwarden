using EmuWarden;

/// <summary>
/// 后台任务里 Kimi 走 ACP：shell 终端由派活宿主代起，和 kimi.exe 是兄弟进程。
/// 进程树照实机：宿主(node) 下面一边是 外壳(python) → cmd → pwsh → kimi.exe → MCP(python)，另一边是 bash → adb。
/// </summary>
static class HostedShellChecks
{
    static void Assert(bool cond, string msg)
    {
        if (!cond) throw new Exception(msg);
    }

    // 假进程号避开真进程；创建时间 1000+pid 与测试里的 StampOf 一致，占用回收时才算还活着。
    static ProcInfo P(int pid, string name, string cmd = null) =>
        new() { Pid = pid, CreateTime = 1000 + pid, Name = name, CmdLine = cmd ?? name, Cwd = @"D:\临时" };

    static ProcessStamp S(ProcInfo p) => new(p.Pid, p.CreateTime);

    static readonly ProcInfo Daemon = P(900010, "node.exe", "node daemon-worker.js"),
        JobHost = P(900009, "python.exe", "python jobhost.py");

    sealed class Session
    {
        public readonly ProcInfo Kimi, Mcp, Shell;
        public readonly List<ProcInfo> Client;
        public int Asked;
        public Witness Witness;

        public Session(int b, params ProcInfo[] otherShells)
        {
            var wrapper = P(b, "python.exe", "python agentjob.py");
            var cmd = P(b + 1, "cmd.exe");
            var pwsh = P(b + 2, "pwsh.exe", "pwsh -File kimi-launcher.ps1 acp");
            Kimi = P(b + 3, "kimi.exe", "kimi.exe acp");
            Mcp = P(b + 5, "python.exe", "python -u server.py");
            Shell = P(b + 10, "bash.exe", "bash -c \"adb shell input keyevent HOME\"");
            Client = new() { Kimi, pwsh, cmd, wrapper, Daemon, JobHost };
            var mine = new HashSet<ProcessStamp>(otherShells.Append(Shell).Select(S));
            Witness = new(Client, S(Mcp), root => { Asked++; return mine.Contains(root); });
        }

        public List<ProcInfo> McpChain => new[] { Mcp, P(Mcp.Pid - 1, "python.exe", "python -u server.py") }.Concat(Client).ToList();
        public ClientIdentity FromMcp() => IdentityResolver.FromChain(McpChain, useProcessAsOwner: true);
    }

    static List<ProcInfo> Adb(int pid, params ProcInfo[] parents) =>
        parents.Prepend(P(pid, "adb.exe", "adb shell input keyevent HOME")).ToList();

    static ClientIdentity Write(List<ProcInfo> chain) => IdentityResolver.FromChain(chain);

    static bool Ok(object r) => (bool)r.GetType().GetProperty("ok")!.GetValue(r)!;

    public static void Run(Action<string, Action> test, Func<List<TargetResolver.EmuWindow>, DeviceManager> makeMgr)
    {
        var win = new TargetResolver.EmuWindow { Kind = "ld", Index = 0, Name = "甲", Hwnd = 0x2000, Pid = 40100, Proc = "dnplayer.exe" };
        DeviceManager Mgr() => makeMgr(new() { win });

        void With(Action body, params Session[] sessions)
        {
            foreach (var s in sessions) Witnesses.Add(s.Witness);
            try { body(); }
            finally { foreach (var s in sessions) Witnesses.Remove(s.Witness); }
        }

        bool Allowed(DeviceManager mgr, List<ProcInfo> chain)
        {
            var r = mgr.AuthorizeAdb(Write(chain), "ld:0", AccessClass.ForegroundWrite, "操作屏幕");
            if (r.Allowed) mgr.EndAdbCall("ld:0", AccessClass.ForegroundWrite, r.LeaseToken, "操作屏幕");
            return r.Allowed;
        }

        test("Kimi 后台任务：MCP 领用后，宿主代起的终端（含子代理、脚本）算同一占用者，释放和关机也认", () =>
        {
            var a = new Session(900020);
            With(() =>
            {
                var mgr = Mgr();
                Assert(Ok(mgr.Acquire("ld:0", a.FromMcp(), "Kimi 测试", "k-1", "normal", false, 0)), "领用");
                Assert(Allowed(mgr, Adb(900031, a.Shell, Daemon, JobHost)), "自己的终端写入被拦");
                var script = P(900032, "python.exe", "python fish.py");
                Assert(Allowed(mgr, Adb(900033, script, a.Shell, Daemon, JobHost)), "终端里跑的脚本被拦");
                var shell = Write(Adb(900034, a.Shell, Daemon, JobHost));
                Assert(shell.Kind == ActorKind.Kimi && shell.AiClientStamp == S(a.Kimi), "没认成这个 kimi.exe：" + shell.DisplayName);
                Assert(Ok(mgr.Release("ld:0", null, shell, false)), "终端里释放不认自己");
                Assert(Ok(mgr.Acquire("ld:0", a.FromMcp(), "再领", "k-2", "normal", false, 0)), "再领用");
                Assert(Ok(mgr.Power("ld:0", "stop", shell, false)), "终端里关机不认自己");
            }, a);
        });

        test("Kimi 后台任务：没领用时终端自动占位记在 kimi.exe 名下，命令结束不回收，MCP 能释放", () =>
        {
            var a = new Session(900020);
            With(() =>
            {
                var mgr = Mgr();
                var shell = Write(Adb(900031, a.Shell, Daemon, JobHost));
                Assert(shell.OwnerStamp == S(a.Kimi), "占用挂在短命终端上：" + shell.OwnerStamp);
                Assert(Allowed(mgr, Adb(900031, a.Shell, Daemon, JobHost)), "自动占位");
                Assert(Ok(mgr.Release(null, null, a.FromMcp(), false)) && Allowed(mgr, Adb(900031, a.Shell, Daemon, JobHost)), "MCP 释放");
                Assert(Ok(mgr.Release("ld:0", null, a.FromMcp(), false)), "MCP 应能释放终端占下的设备");
            }, a);
        });

        test("Kimi 后台任务：另一个会话、别的任务的终端、别家客户端照样互拦", () =>
        {
            var a = new Session(900020);
            var b = new Session(900120);
            var otherTask = P(900200, "bash.exe");
            var claude = new[] { P(900303, "bash.exe"), P(900301, "claude.exe"), Daemon, JobHost };
            var codex = new[] { P(900313, "bash.exe"), P(900311, "codex.exe"), Daemon, JobHost };
            With(() =>
            {
                var mgr = Mgr();
                Assert(Ok(mgr.Acquire("ld:0", a.FromMcp(), "A 占着", "a-1", "normal", false, 0)), "领用");
                Assert(!Allowed(mgr, Adb(900131, b.Shell, Daemon, JobHost)), "另一个 Kimi 会话的终端放行了");
                Assert(!Ok(mgr.Release("ld:0", null, b.FromMcp(), false)), "另一个会话能释放");
                Assert(!Ok(mgr.Release("ld:0", null, Write(Adb(900131, b.Shell, Daemon, JobHost)), false)), "另一个会话的终端能释放");
                Assert(!Allowed(mgr, Adb(900201, otherTask, Daemon, JobHost)), "没人认领的终端放行了");
                Assert(!Allowed(mgr, Adb(900302, claude)) && !Allowed(mgr, Adb(900312, codex)), "别家放行了");

                mgr = Mgr();
                Assert(Allowed(mgr, Adb(900312, codex)), "Codex 自动占位");
                Assert(!Allowed(mgr, Adb(900031, a.Shell, Daemon, JobHost)), "Codex 占着时 Kimi 终端放行了");
                Assert(!Ok(mgr.Release("ld:0", null, a.FromMcp(), false)), "Kimi 能释放别家的占用");
            }, a, b);
        });

        test("Kimi 后台任务：进程链断掉、两个会话都认领、公共宿主，都按认不出受管", () =>
        {
            var a = new Session(900020);
            With(() =>
            {
                var mgr = Mgr();
                Assert(Ok(mgr.Acquire("ld:0", a.FromMcp(), "A 占着", "a-1", "normal", false, 0)), "领用");
                var broken = Write(Adb(900031, a.Shell));
                Assert(broken.Kind != ActorKind.Kimi && !Allowed(mgr, Adb(900031, a.Shell)), "链断了还认成自己");
                var alone = Write(Adb(900035));
                Assert(alone.Kind == ActorKind.Other && !Allowed(mgr, Adb(900035)), "父进程没了还放行");
            }, a);

            var shared = P(900400, "bash.exe");
            var c = new Session(900020, shared);
            var d = new Session(900120, shared);
            With(() => Assert(Write(Adb(900401, shared, Daemon, JobHost)).Kind != ActorKind.Kimi, "两个会话都认领时不能挑一个"), c, d);

            var viaExplorer = new Session(900020);
            var explorer = P(900500, "explorer.exe");
            viaExplorer.Client[4] = explorer;
            With(() =>
            {
                Assert(Write(Adb(900501, viaExplorer.Shell, explorer)).Kind != ActorKind.Kimi, "公共宿主不能当派活宿主");
                Assert(viaExplorer.Asked == 0, "不该问证人");
            }, viaExplorer);
        });

        test("Kimi 的 Herdr 窗口开法和别家客户端的判断不变，不用问证人", () =>
        {
            var a = new Session(900020);
            With(() =>
            {
                var herdr = P(900600, "herdr.exe");
                var pwsh = P(900601, "pwsh.exe");
                var kimi = P(900602, "kimi.exe");
                var mgr = Mgr();
                var mcp = IdentityResolver.FromChain(new() { P(900603, "python.exe"), kimi, pwsh, herdr }, useProcessAsOwner: true);
                Assert(Ok(mgr.Acquire("ld:0", mcp, "窗口里领用", "w-1", "normal", false, 0)), "领用");
                Assert(Allowed(mgr, Adb(900604, P(900605, "bash.exe"), kimi, pwsh, herdr)), "窗口里的终端被拦");
                Assert(Write(Adb(900604, P(900606, "bash.exe"), P(900607, "codex.exe"), Daemon, JobHost)).Kind == ActorKind.Codex, "Codex");
                Assert(a.Asked == 0, "不该问证人");
            }, a);
        });

        test("证人实连：真实进程、控制管道、MCP 端读任务编号，只认同一任务的终端", () => RealProcesses(Mgr()));
    }

    // 宿主下面起两个终端和一个「kimi.exe → 证人」。kimi.exe 借虚拟环境的启动器改名：它会另起一个真的 python 跑脚本。
    const string HostScript = """
        import json, os, subprocess, sys, time
        mcp, kimi, pipe, out = sys.argv[1:]
        def env(task):
            return {**os.environ, 'AGENT_TASK_ID': task}
        def shell(task):
            return subprocess.Popen([sys.executable, '-I', '-c', 'input()'], env=env(task), stdin=subprocess.PIPE)
        witness = subprocess.Popen([kimi, '-I', '-B', '-c',
            "import sys; sys.path.insert(0, sys.argv[1]); import witness; witness.serve('t-1', sys.argv[2], lambda *a: None)",
            mcp, pipe], env=env('t-1'))
        children = [witness, shell('t-1'), shell('t-2')]
        with open(out + '.tmp', 'w') as f:
            json.dump([c.pid for c in children], f)
        os.replace(out + '.tmp', out)
        end = time.monotonic() + 60
        while not os.path.exists(out + '.stop') and time.monotonic() < end:
            time.sleep(0.1)
        for c in children:
            subprocess.run(['taskkill', '/T', '/F', '/PID', str(c.pid)], capture_output=True)
        """;

    static void RealProcesses(DeviceManager mgr)
    {
        string repo = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(repo, "emuwarden_mcp"))) repo = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(repo))!;
        string dir = Path.Combine(Path.GetTempPath(), "emuwarden-witness-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string script = Path.Combine(dir, "host.py"), pids = Path.Combine(dir, "pids.json"), venv = Path.Combine(dir, "venv");
        File.WriteAllText(script, HostScript);
        string pipe = "EmuWarden.Test.Witness." + Guid.NewGuid().ToString("N");
        using var stop = new CancellationTokenSource();
        var server = Task.Run(() => ControlPipe.Serve(mgr, pipe, stop.Token));
        try
        {
            void Run(string exe, params string[] args)
            {
                var psi = new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true };
                foreach (var a in args) psi.ArgumentList.Add(a);
                psi.Environment["EG_TEST_HOST"] = $"\"{Path.Combine(venv, "Scripts", "python.exe")}\" -I -B \"{script}\" " +
                    $"\"{Path.Combine(repo, "emuwarden_mcp")}\" \"{Path.Combine(venv, "Scripts", "kimi.exe")}\" \"\\\\.\\pipe\\{pipe}\" \"{pids}\"";
                using var proc = System.Diagnostics.Process.Start(psi)!;
                Assert(proc.WaitForExit(60_000) && proc.ExitCode == 0, "起进程失败：" + exe + " " + string.Join(' ', args));
            }
            Run("python", "-I", "-m", "venv", "--without-pip", venv);
            File.Copy(Path.Combine(venv, "Scripts", "python.exe"), Path.Combine(venv, "Scripts", "kimi.exe"));
            // 宿主经 WMI 创建，父进程是系统的 WmiPrvSE：测试进程不能出现在链上（那会被认成 EmuWarden 自己）。
            // 不能靠中间进程退出来断链，退出后的进程对象常常还查得到。
            Run("powershell", "-NoProfile", "-NonInteractive", "-Command",
                "$s = New-CimInstance -CimClass (Get-CimClass Win32_ProcessStartup) -ClientOnly -Property @{ShowWindow=[uint16]0};" +
                "exit [int](Invoke-CimMethod -ClassName Win32_Process -MethodName Create " +
                "-Arguments @{CommandLine=$env:EG_TEST_HOST; ProcessStartupInformation=[CimInstance]$s}).ReturnValue");

            var until = DateTime.Now.AddSeconds(30);
            while (!File.Exists(pids) && DateTime.Now < until) Thread.Sleep(100);
            var ids = System.Text.Json.JsonSerializer.Deserialize<int[]>(File.ReadAllText(pids))!;

            ClientIdentity From(int shellPid)
            {
                var shell = ProcInfo.Read(shellPid, deep: false);
                var chain = ProcInfo.Chain(shell, 48);
                Assert(!chain.Exists(p => p.Pid == Environment.ProcessId), "宿主还挂在测试进程下面");
                chain.Insert(0, new() { Pid = 900901, ParentPid = shellPid, CreateTime = shell.CreateTime + 1, Name = "adb.exe", Cwd = dir });
                return IdentityResolver.FromChain(chain);
            }

            var same = From(ids[1]);
            while (same.Kind != ActorKind.Kimi && DateTime.Now < until) { Thread.Sleep(200); same = From(ids[1]); }
            Assert(same.Kind == ActorKind.Kimi && same.AiClientStamp?.Pid == ids[0], "同一任务的终端没认成客户端：" + same.ChainText);
            var other = From(ids[2]);
            Assert(other.Kind != ActorKind.Kimi, "别的任务的终端认成了客户端：" + other.ChainText);
        }
        finally
        {
            File.WriteAllText(pids + ".stop", "");
            stop.Cancel();
            server.Wait(5000);
            // 宿主收到停止信号后还要结束子进程，文件松开前删不掉，重试到删干净
            for (int i = 0; i < 50 && Directory.Exists(dir); i++)
            {
                Thread.Sleep(200);
                try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }
}
