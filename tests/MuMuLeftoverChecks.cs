using System.Diagnostics;
using EmuWarden;

/// <summary>MuMu 死了没退干净、命令行不回话时，关机和开机还走得通；模拟器不会被不相干的命令顺带结束。用临时进程，不碰模拟器。</summary>
static class MuMuLeftoverChecks
{
    static void Assert(bool cond, string msg)
    {
        if (!cond) throw new Exception(msg);
    }

    /// <summary>一个等着输入、不会自己退的程序。</summary>
    static Process Waiting(string command = "set /p x=") => Process.Start(new ProcessStartInfo("cmd.exe", "/d /c " + command)
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true });

    static TargetResolver.EmuWindow MuMu(Process p) => new() { Kind = "mumu", Index = 0, Pid = p.Id, Proc = "MuMuNxDevice.exe", Name = "MuMu" };

    static void End(Process p)
    {
        try { p.Kill(true); } catch { }
        p.WaitForExit(5000);
    }

    public static void Run(Action<string, Action> test)
    {
        test("MuMu 没退干净：正常退出不动手，卡住才结束它的后台服务，有别的 MuMu 开着就不动", () =>
        {
            var devices = new List<(int Pid, bool Exited)>();
            var killed = new List<int>();
            Action<int> freed = pid => { killed.Add(pid); devices.RemoveAll(d => d.Exited); };
            string Clear(Action<int> kill) => MuMuLeftover.Clear(name => name == "MuMuNxDevice" ? devices.ToList() : [(900, false)], kill, 300, 300);

            Assert(Clear(freed) == null && killed.Count == 0, "没有 MuMu");
            devices.Add((1, false));
            Assert(Clear(freed) == null && killed.Count == 0, "好好开着的");
            devices[0] = (1, true);
            Task.Delay(100).ContinueWith(_ => devices = new());
            Assert(Clear(freed) == null && killed.Count == 0, "正在正常退出的，等它自己走完");
            devices = [(1, true), (2, false)];
            Assert(Clear(freed)?.Contains("另外开着的") == true && killed.Count == 0, "还有别的开着，服务是共用的");
            devices = [(1, true)];
            Assert(Clear(freed) == null && killed.SequenceEqual([900]), "卡住的要清掉");
            devices = [(1, true)];
            Assert(Clear(_ => { })?.Contains("重启电脑") == true, "清不掉要说明");
        });

        test("关 MuMu：命令行不回话时，主进程没了就算关好；没让强制不结束它，强制才结束", () =>
        {
            (int, string) Silent(string args, int ms) => (-1, "超时");
            var p = Waiting();
            try
            {
                Assert(EmulatorCommands.CloseMuMu(Silent, 0, MuMu(p), false, 1)?.Contains("关机超时") == true && !p.HasExited, "不强制就不动它");
                Assert(EmulatorCommands.CloseMuMu(Silent, 0, MuMu(p), true, 1) == null && p.WaitForExit(3000), "强制要真的关掉");
                var clock = Stopwatch.StartNew();
                Assert(EmulatorCommands.CloseMuMu(Silent, 0, MuMu(p), false, 20) == null && clock.ElapsedMilliseconds < 3000, "已经没了的马上算关好");
            }
            finally { End(p); }
        });

        test("退了但还有人拿着句柄的进程认得出来，活着的和没有的不算", () =>
        {
            var p = Waiting();
            Assert(!ExitWatch.HasExited(p.Id), "活着");
            End(p);
            Assert(ExitWatch.HasExited(p.Id), "退了，句柄还在");
            Assert(!ExitWatch.HasExited(0x7FFFFFF0), "没有这个进程");
        });

        test("开模拟器的程序退了以后，它的进程号一直占着，分不给别人的命令", () =>
        {
            // 外层是开它的程序，里层当模拟器
            var launcher = Waiting("ping.exe -n 60 127.0.0.1 >nul");
            int launcherPid = launcher.Id;
            ProcInfo child = null;
            var pids = new int[8192];
            SpinWait.SpinUntil(() =>
            {
                Native.EnumProcesses(pids, pids.Length * 4, out int size);
                child = pids.Take(size / 4).Select(pid => ProcInfo.Read(pid, deep: false))
                    .FirstOrDefault(i => i != null && i.ParentPid == launcherPid && i.Name.Equals("ping.exe", StringComparison.OrdinalIgnoreCase));
                return child != null;
            }, 5000);
            Assert(child != null, "里层没起来");
            try
            {
                var watch = ExitWatch.Open(child.Pid, parentToo: true);
                using (var plain = ExitWatch.Open(child.Pid)) Assert(plain.ParentPid == 0, "没要就不拿");
                Assert(watch.ParentPid == launcherPid, "要拿住开它的那个");
                launcher.Kill();
                launcher.WaitForExit(5000);
                launcher.Dispose();
                Assert(ProcInfo.Read(launcherPid, deep: false) != null, "拿着的时候进程号还占着");
                watch.Dispose();   // 放开就还给系统，下一条验；这里控制台宿主也拿着它，不好验
            }
            finally { try { using var c = Process.GetProcessById(child.Pid); End(c); } catch (ArgumentException) { } }
        });

        test("雷电的开机命令退得快：管家自己发的那条留着句柄，下次开机才换掉", () =>
        {
            string tool = Path.Combine(AppPaths.Current.Sandbox, "launcher-check.exe");   // 只许运行沙盒里的程序
            File.Copy(Environment.GetEnvironmentVariable("ComSpec"), tool, true);
            int Launch(string key)
            {
                int pid = 0;
                var (code, _) = ExternalCommand.Run(tool, "/d /c exit 0", 5000,
                    launcher => EmulatorCommands.KeepLauncher(key, pid = launcher));
                Assert(code == 0, "命令要跑完");
                return pid;
            }
            int first = Launch("ld:90"), other = Launch("ld:91");
            Assert(ExitWatch.HasExited(first) && ExitWatch.HasExited(other), "跑完了还拿着，各台各拿各的");
            Launch("ld:90");
            Assert(SpinWait.SpinUntil(() => !ExitWatch.HasExited(first), 3000) && ExitWatch.HasExited(other), "只换掉这一台的");
        });
    }
}
