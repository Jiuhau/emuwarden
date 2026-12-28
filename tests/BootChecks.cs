using System.Diagnostics;
using System.Text.Json;
using EmuWarden;

/// <summary>模拟器开机途中没了：崩溃就再开一次，被关掉就马上报，占用不丢，记录写清原因。拿 cmd.exe 当模拟器主进程。</summary>
static class BootChecks
{
    static void Assert(bool cond, string msg)
    {
        if (!cond) throw new Exception(msg);
    }

    const int CrashCode = unchecked((int)0xC0000008);

    /// <summary>一个等着的进程，按一下就用指定的退出码退出。</summary>
    sealed class Fake : IDisposable
    {
        readonly Process _p;
        public int Pid => _p.Id;
        public bool Alive => !_p.HasExited;
        public Fake(int code) => _p = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c set /p x= & exit {code}")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true });
        public void Exit()
        {
            _p.StandardInput.WriteLine("x");
            _p.WaitForExit(5000);
        }
        public void Dispose()
        {
            if (!_p.HasExited) _p.Kill();
            _p.Dispose();
        }
    }

    sealed class NoLock : IDisposable { public void Dispose() { } }

    static DeviceManager Mgr(List<TargetResolver.EmuWindow> wins, Func<DateTime> clock) =>
        new(new EmuConfig { EnableGateway = false }, new TargetResolver())
        {
            Now = clock, WindowsOverride = () => wins, ProcessesOverride = () => new(), LockDevice = _ => new NoLock(),
            StampOf = pid => new ProcessStamp(pid, 1000 + pid), PowerStartHandler = (_, _) => null, PowerStopHandler = (_, _, _) => null,
        };

    static TargetResolver.EmuWindow Win(int index, int pid) =>
        new() { Kind = "ld", Index = index, Name = "雷电 " + index, Hwnd = 0x5000 + index, Pid = pid, Proc = "dnplayer.exe" };

    public static void Run(Action<string, Action> test)
    {
        test("开机途中模拟器没了马上收手：分得清自己崩溃和被关掉", () =>
        {
            BootResult Wait(Fake f, int exitAtRound)
            {
                int round = 0;
                return BootWait.Until(20, () => { if (++round == exitAtRound) f.Exit(); return false; }, () => f.Alive ? f.Pid : null, 20);
            }
            var clock = Stopwatch.StartNew();
            using (var crash = new Fake(CrashCode))
                Assert(Wait(crash, 3) is { Crashed: true } r && r.Error.Contains("c0000008"), "崩溃要认出来，并写出代码");
            using (var closed = new Fake(0))
                Assert(Wait(closed, 3) is { Crashed: false } r && r.Error.Contains("被关掉"), "正常退出算被关掉");
            using (var killed = new Fake(1))
                Assert(Wait(killed, 3) is { Crashed: false }, "被结束进程（退出码 1）不算崩溃");
            Assert(clock.Elapsed.TotalSeconds < 10, "不能等满时限：" + clock.Elapsed);

            Assert(BootWait.Until(5, () => true, () => null, 20).Error == null, "就绪了就成功");
            Assert(BootWait.Until(1, () => false, () => null, 20) is { Crashed: false } never && never.Error.Contains("启动超时"),
                "从没见过进程就照旧等满：可能只是认不出，不能当成崩溃");
            int n = 0;
            using var steady = new Fake(0);
            Assert(BootWait.Until(5, () => n >= 8, () => ++n % 2 == 0 ? null : steady.Pid, 20).Error == null, "进程扫描隔一轮漏一次，不算没了");
            Assert(!ExitWatch.IsCrash(0xFFFFFFFF) && !ExitWatch.IsCrash(0xC000013A) && !ExitWatch.IsCrash(null) && ExitWatch.IsCrash(0xC0000005),
                "被程序结束（-1）和 Ctrl+C 不算崩溃");
        });

        test("雷电命令行工具自己崩了就重发，见效了或正常结束就停", () =>
        {
            (int Code, string Output, int Runs) Run(int crashes, int code = CrashCode, Func<bool> done = null)
            {
                int runs = 0;
                var (c, o) = EmulatorCommands.RunLd(() => ++runs > crashes ? (0, "好") : (code, ""), done ?? (() => false), 0);
                return (c, o, runs);
            }
            Assert(Run(0) == (0, "好", 1), "正常时只发一次");
            Assert(Run(2) == (0, "好", 3), "崩两次后成功：" + Run(2));
            Assert(Run(99) == (CrashCode, "", 5), "一直崩，发五次就停：" + Run(99));
            Assert(Run(99, 1).Runs == 1 && Run(99, -1).Runs == 1, "普通报错和超时不重发");
            Assert(Run(99, done: () => true).Runs == 1, "已经见效就不再发");
        });

        test("开机时自己崩溃就再开一次，只重开一次；被关掉的不重开", () =>
        {
            var mgr = Mgr(new(), () => DateTime.Now);
            var limits = new List<int>();
            string Start(params BootResult[] results)
            {
                limits.Clear();
                return mgr.StartWithRetry("ld:40", s => { limits.Add(s); return results[limits.Count - 1]; });
            }
            var crash = new BootResult("崩溃了", true);
            Assert(Start(crash, default) == null && limits.Count == 2, "第二次开起来就算成功");
            Assert(limits[1] <= limits[0], "两次共用原来的时限");
            Assert(Start(crash, crash).Contains("重开一次还是这样") && limits.Count == 2, "再崩就报失败，不一直试");
            Assert(Start(new BootResult("被关掉了")) == "被关掉了" && limits.Count == 1, "被关掉的不重开");
            Assert(Start(default(BootResult)) == null && limits.Count == 1, "正常开机只开一次");
        });

        test("雷电清单：并发合并，2 秒内共用，强制刷新和发电源命令都绕开旧结果", () =>
        {
            var mgr = Mgr(new(), () => DateTime.Now);
            var ld = mgr.Ld;
            long now = 0;
            ld.Clock = () => now;
            int count = 0;
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            ld.Run = (args, _, _) =>
            {
                Interlocked.Increment(ref count);
                entered.Set();
                release.Wait(5000);
                return (0, "3,窗,口,0,0,0,-1,-1,1280,720,240");
            };
            var caller = new ClientIdentity { ClientStamp = new(123, 456) };
            var readers = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
                ControlPipe.Dispatch(mgr, new() { op = "ld_inventory" }, caller))).ToArray();
            Assert(entered.Wait(5000), "清单查询开始");
            release.Set();
            Task.WaitAll(readers);
            Assert(count == 1 && readers.All(t => JsonSerializer.SerializeToElement(t.Result).GetProperty("ok").GetBoolean()), "只查一次");
            now = 1999;
            Assert(ld.Query("读屏").Running[3] == false && count == 1, "两秒内共用");
            now = 2000;
            ld.Query("面板");
            Assert(count == 2, "到期重查");
            ld.Query("开机前", fresh: true);
            Assert(count == 3, "强制重查");
            ld.Send("launch", 3, 100, "测试");
            ld.Query("读屏");
            Assert(count == 5, "发命令后必须再查");
        });

        test("雷电清单：只重查清单，空输出和异常退出都不能冒充成功，恢复后立即可用", () =>
        {
            var ld = new LdInventory(new()) { Pause = _ => { } };
            const string row = "0,unit,123,456,1,321,654,1920,1080,280";
            int count = 0;
            LdInventory.Answer Read(params (int, string)[] answers)
            {
                count = 0;
                ld.Run = (args, _, launched) => { launched(812); return answers[count++]; };
                return ld.Query("测试调用方", fresh: true);
            }
            Assert(Read((CrashCode, row), (0, row)).Running[0] && count == 2, "异常退出的完整行也要重查");
            Assert(Read((0, ""), (0, row)).Running[0] && count == 2, "暂时空白");
            Assert(Read(Enumerable.Repeat((0, ""), 5).ToArray()).Error.Contains("查询失败") && count == 5, "持续空白");
            Assert(Read((1, "错误")).Error.Contains("0x00000001") && count == 1, "普通失败不重试");
            Assert(Read((0, row + "\n0,坏行")).Error.Contains("查询失败"), "不接受部分清单");
            var failure = Read(Enumerable.Repeat((CrashCode, row), 5).ToArray());
            Assert(failure.Error.Contains("查询失败") && failure.Error.Contains("c0000008") && count == 5, "连续异常");
            ld.Run = (_, _, _) => (0, row);
            Assert(ld.Query("恢复").Running[0], "失败不缓存");
            var lines = File.ReadAllLines(Path.Combine(Log.Dir, $"{DateTime.Now:yyyy-MM-dd}.log"))
                .Where(s => s.Contains("ldconsole list2") && s.Contains("测试调用方")).ToArray();
            Assert(lines.Length == 7 && lines[^1].Contains("第 5 次") && lines[^1].Contains("PID 812") &&
                lines.All(s => !s.Contains(row)), "每次异常写一条，不写清单");
        });

        test("雷电开机命令卡住时仍能查清单，发命令前后各作废一次", () =>
        {
            var ld = new LdInventory(new());
            int reads = 0;
            using var started = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            ld.Run = (args, _, _) =>
            {
                if (args == "list2") return (0, $"3,第{++reads}次,0,0,0,-1,-1,1280,720,240");
                started.Set();
                release.Wait(10000);
                return (0, "");
            };
            ld.Query("开机前");
            var launch = Task.Run(() => ld.Send("launch", 3, 25000, "测试"));
            try
            {
                Assert(started.Wait(5000), "开机命令已发出");
                var reader = Task.Run(() => ld.Query("另一台读屏"));
                Assert(reader.Wait(3000) && reader.Result.Text.Contains("第2次"), "开机未返回也能重新查询");
            }
            finally
            {
                release.Set();
                launch.Wait();
            }
            Assert(ld.Query("开机后").Text.Contains("第3次"), "开机期间的结果也已作废");
        });

        test("雷电清单：发电源命令前开始的查询晚返回，不能写回旧结果", () =>
        {
            var ld = new LdInventory(new());
            int reads = 0;
            using var started = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            ld.Run = (args, _, _) =>
            {
                if (args != "list2") return (0, "");
                if (++reads == 1)
                {
                    started.Set();
                    release.Wait(10000);
                }
                return (0, $"3,第{reads}次,0,0,0,-1,-1,1280,720,240");
            };
            var reader = Task.Run(() => ld.Query("旧查询"));
            try
            {
                Assert(started.Wait(5000), "旧查询已开始");
                var quit = Task.Run(() => ld.Send("quit", 3, 10000, "测试"));
                Assert(quit.Wait(3000), "关机命令不等旧查询");
            }
            finally
            {
                release.Set();
                reader.Wait();
            }
            Assert(ld.Query("关机后").Text.Contains("第2次"), "旧查询没有回填缓存");
        });

        test("雷电清单连续失败不影响管家按进程判断电源状态", () =>
        {
            var mgr = Mgr(new(), () => DateTime.Now);
            mgr.PowerStartHandler = null;
            mgr.PowerStopHandler = null;
            int calls = 0;
            mgr.Ld.Pause = _ => { };
            mgr.Ld.Run = (_, _, _) => { calls++; return (CrashCode, ""); };
            Assert(mgr.Ld.Query("面板").Error.Contains("查询失败") && calls == 5, "清单重试五次");
            var reply = JsonSerializer.SerializeToElement(mgr.Power("ld:3", "stop", null, false));
            Assert(reply.GetProperty("state").GetString() == "already_offline" && calls == 5, "只看进程，不查清单、不发命令");
        });

        test("开机超过 45 秒，领用不会被当成心跳超时收走；开完重新计时", () =>
        {
            var now = DateTime.Now;
            var wins = new List<TargetResolver.EmuWindow>();
            var mgr = Mgr(wins, () => now);
            var me = new ClientIdentity { Kind = ActorKind.Manual, ActorKey = "k", DisplayName = "甲", OwnerStamp = new(64001, 65001), ClientStamp = new(64002, 65002) };
            mgr.PowerStartHandler = (_, _) =>
            {
                for (int i = 0; i < 14; i++) { now = now.AddSeconds(5); mgr.Status(); }   // 查状态会顺带回收过期占用
                wins.Add(Win(41, 64003));
                return null;
            };
            var got = JsonSerializer.SerializeToElement(mgr.Acquire("ld:41", me, "慢开机", "req-slow", null, true, 0));
            Assert(got.GetProperty("ok").GetBoolean() && got.GetProperty("state").GetString() == "acquired", got.ToString());
            string State()
            {
                mgr.SweepIdle();
                return JsonSerializer.SerializeToElement(mgr.Status("ld:41")).GetProperty("devices")[0].GetProperty("state").GetString();
            }
            now = now.AddSeconds(40);
            Assert(State() == "held", "开完重新计 45 秒");
            now = now.AddSeconds(10);
            Assert(State() == "available", "之后还是照常按心跳回收");
        });

        test("模拟器自己崩溃和被关掉，记录里写得不一样", () =>
        {
            var now = DateTime.Now;
            var wins = new List<TargetResolver.EmuWindow>();
            var mgr = Mgr(wins, () => now);
            void Sweep(int times) { for (int i = 0; i < times; i++) { now = now.AddSeconds(5); mgr.SweepIdle(); } }
            string Who(int code)
            {
                using var f = new Fake(code);
                wins.Add(Win(42, f.Pid));
                Sweep(1);
                f.Exit();
                wins.Clear();
                Sweep(2);
                var last = JsonSerializer.SerializeToElement(mgr.Status()).GetProperty("external_power")[0];
                Assert(last.GetProperty("action").GetString() == "stop", "动作仍叫 stop：" + last);
                return last.GetProperty("who").GetString();
            }
            Sweep(1);
            Assert(Who(CrashCode) == "模拟器程序自己崩溃（c0000008）", "崩溃要写明");
            Assert(Who(0) == null, "正常退出不能写成崩溃，也不瞎猜是谁");
        });
    }
}
