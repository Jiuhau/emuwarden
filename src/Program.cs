using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace EmuWarden;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        // 取帧工作进程：只跟父进程说话，不碰路径配置、不碰托盘
        if (args.Contains(LdFrameWorker.Flag)) { LdFrameWorker.Run(args); return; }
        // 什么都没做之前先查：隔离实例配得不对，连退出信号和查状态都会发到正式那份
        try { _ = AppPaths.Current; }
        catch (IsolationException e) { Refuse(e); return; }
        catch (Exception) { }   // 路径配置写坏了：下面打开托盘那步会说
        if (args.Contains("--quit"))
        {
            try { using var ev = EventWaitHandle.OpenExisting(TrayApp.QuitEventName); ev.Set(); } catch { }
            return;
        }
        if (args.Contains("--fake-emulator")) { FakeEmulator.Run(args); return; }
        if (args.Length == 2 && args[0] == "--probe") { Probe.Run(int.Parse(args[1])); return; }
        if (args.Length > 0 && args[0] == "console-plugin")
        {
            Cli.Attach();
            Environment.ExitCode = ConsolePlugin.Cli(args, Console.Out);
            return;
        }

        if (args.Length > 0 && args[0] is "status" or "power" or "release" or "acquire" or "--status" or "--done")
        {
            Environment.ExitCode = Cli.Run(args);
            return;
        }

        // 单实例锁的名字跟着 paths.json 的 Instance 走，所以先读路径配置
        try { _ = AppPaths.Current; }
        catch (Exception e)
        {
            MessageBox.Show("路径配置读不了，EmuWarden 没有启动：\n" + e.Message, "模拟器管家（EmuWarden）");
            return;
        }
        using var mutex = new Mutex(true, AppPaths.Current.Scoped(@"Local\EmuWarden.SingleInstance"), out bool first);
        if (!first) return;
        if (AppPaths.Current.TestEmulatorProcess is { } fake) TargetResolver.UseTestEmulator(fake);
        EmuConfig cfg;
        try { cfg = EmuConfig.Load(args); }
        catch (IsolationException e) { Refuse(e); return; }
        catch (InvalidDataException e)
        {
            if (AppPaths.Current.Isolated) Refuse(e);
            else MessageBox.Show(e.Message, "模拟器管家（EmuWarden）");
            return;
        }
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => Log.Error("界面线程异常", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Line("[崩溃] " + e.ExceptionObject);
        Application.Run(new TrayApp(cfg));
    }

    /// <summary>没有人看着的测试里不能弹窗等人点。</summary>
    static void Refuse(Exception e)
    {
        Cli.Attach();
        Console.Error.WriteLine(e.Message);
        Environment.ExitCode = 4;
    }
}

sealed class FakeEmulator : Form
{
    protected override bool ShowWithoutActivation => true;

    public static void Run(string[] args)
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        int x = 300, y = 300, w = 900, h = 520, secs = 20;
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == "--rect")
            {
                var p = args[i + 1].Split(',').Select(int.Parse).ToArray();
                (x, y, w, h) = (p[0], p[1], p[2], p[3]);
            }
            if (args[i] == "--seconds") secs = int.Parse(args[i + 1]);
        }
        var f = new FakeEmulator
        {
            Text = "假模拟器（EmuWarden 测试用）",
            StartPosition = FormStartPosition.Manual,
            Bounds = new Rectangle(x, y, w, h),
            BackColor = Color.FromArgb(32, 36, 44),
        };
        f.Controls.Add(new Label
        {
            Text = "EmuWarden 测试窗口，几秒后自动关闭",
            ForeColor = Color.White, AutoSize = true, Location = new Point(20, 20),
        });
        var t = new System.Windows.Forms.Timer { Interval = secs * 1000 };
        t.Tick += (_, _) => f.Close();
        t.Start();
        Application.Run(f);
    }
}

static class Probe
{
    public static void Run(int pid)
    {
        var p = ProcInfo.Read(pid, deep: true);
        Log.Line(p == null ? $"probe {pid}: null" : $"probe {pid}: name={p.Name} parent={p.ParentPid} cwd={p.Cwd ?? "(null)"} cmd={p.CmdLine}");
    }
}

/// <summary>命令行客户端：统一经 EmuWarden.Control.v2 命名管道调控制面。</summary>
static class Cli
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern bool AttachConsole(int pid);

    /// <summary>窗口程序借用调起它的控制台，输出按 UTF-8。</summary>
    internal static void Attach()
    {
        AttachConsole(-1);
        try { Console.OutputEncoding = new UTF8Encoding(false); } catch { }
    }

    public static int Run(string[] args)
    {
        Attach();
        var utf8 = new UTF8Encoding(false);

        object req = BuildRequest(args);
        if (req == null)
        {
            Console.Error.WriteLine("用法：EmuWarden.exe status | power <start|stop|restart> <ld:N|mumu:N> [--force] | release [ld:N|mumu:N] [--close]");
            return 2;
        }

        try
        {
            using var pipe = new NamedPipeClientStream(".", ControlPipe.PipeName, PipeDirection.InOut);
            pipe.Connect(3000);
            byte[] data = utf8.GetBytes(JsonSerializer.Serialize(req) + "\n");
            pipe.Write(data, 0, data.Length);
            pipe.Flush();
            using var reader = new StreamReader(pipe, utf8);
            string resp = reader.ReadToEnd();
            Console.Out.WriteLine(resp);
            Console.Out.Flush();
            using var doc = JsonDocument.Parse(resp);
            return doc.RootElement.TryGetProperty("ok", out var ok) && ok.GetBoolean() ? 0 : 1;
        }
        catch (TimeoutException)
        {
            Console.Out.WriteLine("EmuWarden 没在运行。请先启动 " + Environment.ProcessPath);
            return 3;
        }
    }

    static object BuildRequest(string[] args)
    {
        string cmd = args[0];
        if (cmd is "status" or "--status")
            return new { op = "status", device = args.Length > 1 ? args[1] : null };
        if (cmd == "power" && args.Length >= 3)
            return new { op = "power", action = args[1], device = args[2], force = args.Contains("--force") };
        if (cmd == "release")
            return new { op = "release", device = args.Length > 1 && !args[1].StartsWith("--") ? args[1] : null, close = args.Contains("--close") };
        if (cmd == "--done")
            return new { op = "release", device = args.Length > 1 ? args[1] : null, close = true };
        return null;
    }
}
