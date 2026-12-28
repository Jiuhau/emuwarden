using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace EmuWarden;

/// <summary>用厂商命令行开关模拟器，并等到真开好、真退出。每一步都要等外部命令，不能拿着锁调。</summary>
static class EmulatorCommands
{
    /// <summary>每台最近一次开机用的 ldconsole，一直拿着：它退得太快，巡检来不及拿住。为什么要拿见 <see cref="ExitWatch"/>。</summary>
    static readonly ConcurrentDictionary<string, ExitWatch> Launchers = new();

    internal static void KeepLauncher(string key, int pid)
    {
        if (ExitWatch.Open(pid) is { } launcher)
            Launchers.AddOrUpdate(key, launcher, (_, old) => { old.Dispose(); return launcher; });
    }

    public static BootResult Start(EmuConfig cfg, string key, int seconds, Func<int?> pid, LdInventory ld, string who)
    {
        if (!int.TryParse(key[(key.IndexOf(':') + 1)..], out int idx) || idx < 0)
            return new("设备编号无效");
        if (key.StartsWith("ld:"))
        {
            string exe = cfg.LdConsoleExe;
            if (string.IsNullOrEmpty(exe) || !File.Exists(exe)) return new(AppPaths.Current.MissingEmulatorHint ?? "找不到 ldconsole.exe");
            int attempt = 0;
            var (code, outp) = RunLd(() => ld.Send("launch", idx, 25000, who, ++attempt,
                launcher => KeepLauncher(key, launcher)), () => pid() != null);
            if (ExitWatch.IsCrash((uint)code) && pid() == null)
                return new($"雷电的命令行工具连着崩溃（{code:x8}），开机命令没发出去");
            if (code != 0 && !string.IsNullOrWhiteSpace(outp))
            {
                Log.Line($"电源 {key}：ldconsole 启动失败：{outp}");
                return new($"ldconsole 启动失败：{outp}");
            }
            return WaitBootReady(cfg, key, seconds, pid);
        }
        if (key.StartsWith("mumu:"))
        {
            string exe = cfg.MuMuCliExe;
            if (string.IsNullOrEmpty(exe) || !File.Exists(exe)) return new(AppPaths.Current.MissingEmulatorHint ?? "找不到 mumu-cli.exe");
            if (MuMuLeftover.Clear() is { } stuck) return new(stuck);
            var (code, outp) = ExternalCommand.Run(exe, $"control --vmindex {idx} launch", 30000);
            if (code != 0)
            {
                Log.Line($"电源 {key}：mumu-cli 启动失败：{outp}");
                return new($"mumu-cli 启动失败：{outp}");
            }
            return WaitBootReady(cfg, key, seconds, pid);
        }
        return new("不支持的模拟器类型");
    }

    /// <summary>
    /// 等模拟器系统真就绪。
    /// 坑在这里：adb 只会自动认出本机模拟器的 `emulator-&lt;控制台端口&gt;`，
    /// `127.0.0.2:5555` / `127.0.0.1:16384` 这种 TCP 序列号必须先 `adb connect` 才存在。
    /// 旧实现只拿 TCP 序列号去 getprop，冷启动（以及 adb 服务重启后）一直是「device not found」，
    /// 白等到超时报「启动失败」，其实系统早就起来了——然后没人用它，5 分钟空闲又被自动关掉。
    /// 所以每轮都先做一次幂等 connect，雷电再加一条 `emulator-N` 的兜底探测。
    /// </summary>
    static BootResult WaitBootReady(EmuConfig cfg, string key, int timeoutSec, Func<int?> pid)
    {
        string adb = cfg.PreferredAdbExe;
        if (string.IsNullOrEmpty(adb)) return new("找不到可用的 adb.exe");

        // 明着指到网关端口（也就顺带去掉端口环境变量），免得变量指到别处时一直等不到就绪
        string via = cfg.EnableGateway ? $"-P {cfg.GatewayPort} " : "";

        bool BootCompleted(string serial)
        {
            var (c, o) = ExternalCommand.Run(adb, via + $"-s {serial} shell getprop sys.boot_completed", 4000);
            return c == 0 && o.Trim() == "1";
        }

        bool Ready()
        {
            if (key.StartsWith("ld:") && int.TryParse(key[3..], out int idx))
            {
                string serial = $"127.0.0.2:{5555 + idx * 2}";
                ExternalCommand.Run(adb, via + $"connect {serial}", 4000);
                if (BootCompleted(serial)) return true;
                // 还没 connect 上，但 adb 可能已经按 emulator-<控制台端口> 认出它了
                if (BootCompleted($"emulator-{5554 + idx * 2}"))
                {
                    ExternalCommand.Run(adb, via + $"connect {serial}", 4000);
                    return true;
                }
            }
            else if (key.StartsWith("mumu:") && int.TryParse(key[5..], out int midx))
            {
                string muCli = cfg.MuMuCliExe;
                if (!string.IsNullOrEmpty(muCli))
                {
                    var (_, info) = ExternalCommand.Run(muCli, $"info --vmindex {midx}", 4000);
                    var m = Regex.Match(info, @"""adb_port""\s*:\s*(\d+)");
                    if (m.Success)
                    {
                        string serial = $"127.0.0.1:{m.Groups[1].Value}";
                        ExternalCommand.Run(adb, via + $"connect {serial}", 4000);
                        if (BootCompleted(serial)) return true;
                    }
                }
            }
            return false;
        }
        return BootWait.Until(timeoutSec, Ready, pid);
    }

    public static string Close(EmuConfig cfg, string key, TargetResolver.EmuWindow w, bool force, AppPaths paths = null, LdInventory ld = null, string who = null)
    {
        try
        {
            // 隔离实例只关沙盒里的假模拟器：别的进程一律不动
            paths ??= AppPaths.Current;
            if (paths.Instance != null && w != null && !Isolation.OwnsProcess(w.Pid, paths))
                return "不是这个隔离实例的模拟器，没有关";
            if (key.StartsWith("test:") && w != null)
            {
                using var fake = Process.GetProcessById(w.Pid);
                fake.CloseMainWindow();
                return fake.WaitForExit(10000) ? null : "假模拟器未退出";
            }
            if (!int.TryParse(key[(key.IndexOf(':') + 1)..], out int idx) || idx < 0)
                return "认不出是第几号模拟器";
            if (key.StartsWith("ld:"))
            {
                string exe = cfg.LdConsoleExe;
                if (string.IsNullOrEmpty(exe) || !File.Exists(exe)) return "找不到 ldconsole.exe";
                int attempt = 0;
                RunLd(() => ld.Send("quit", idx, 10000, who, ++attempt), () => w != null && WaitExit(w.Pid, 0));
                if (w != null && WaitExit(w.Pid, 15)) return null;
                if (force && w != null)
                {
                    try { Process.GetProcessById(w.Pid).Kill(); } catch { }
                    if (WaitExit(w.Pid, 10)) return null;
                }
                return w == null || WaitExit(w.Pid, 10) ? null : "发了关机命令，雷电仍未退出";
            }
            if (key.StartsWith("mumu:"))
            {
                string exe = cfg.MuMuCliExe;
                if (string.IsNullOrEmpty(exe) || !File.Exists(exe)) return "找不到 mumu-cli.exe";
                return CloseMuMu((args, ms) => ExternalCommand.Run(exe, args, ms), idx, w, force);
            }
            return "未知模拟器类型";
        }
        catch (Exception ex) { return ex.Message; }
    }

    /// <param name="run">跑 mumu-cli：参数、最多等几毫秒。</param>
    internal static string CloseMuMu(Func<string, int, (int code, string output)> run, int idx, TargetResolver.EmuWindow w, bool force, int seconds = 30)
    {
        var (code, outp) = run($"control --vmindex {idx} shutdown", 15000);
        var em = Regex.Match(outp, @"""errcode""\s*:\s*(-?\d+)[\s\S]*?""errmsg""\s*:\s*""([^""]*)""");
        if (em.Success && em.Groups[1].Value != "0") return $"mumu-cli 报错：{em.Groups[2].Value}";
        var until = DateTime.Now.AddSeconds(seconds);
        while (DateTime.Now < until)
        {
            // 主进程没了就是关了；它死了没退干净时 mumu-cli 不回话，问不出来
            if (w != null && (ExitWatch.HasExited(w.Pid) || WaitExit(w.Pid, 0))) return null;
            var (_, info) = run($"info --vmindex {idx}", 6000);
            if (Regex.IsMatch(info, @"""is_process_started""\s*:\s*false")) return null;
            Thread.Sleep(1000);
        }
        if (force && w != null)
        {
            try { Process.GetProcessById(w.Pid).Kill(); } catch { }
            if (WaitExit(w.Pid, 10)) return null;
        }
        return $"MuMu 关机超时（退出码 {code}）";
    }

    /// <summary>ldconsole 偶尔一启动就自己崩掉，命令没发出去。开机、关机多发一遍没有副作用，崩了就重发。</summary>
    /// <param name="done">已经见效，不用再发。</param>
    internal static (int code, string output) RunLd(Func<(int code, string output)> run, Func<bool> done, int pauseMs = 1000)
    {
        for (int left = 4; ; left--)
        {
            var r = run();
            if (left == 0 || !ExitWatch.IsCrash((uint)r.code)) return r;
            Thread.Sleep(pauseMs);
            if (done()) return r;
        }
    }

    static bool WaitExit(int pid, int seconds)
    {
        try { using var p = Process.GetProcessById(pid); return p.WaitForExit(seconds * 1000); }
        catch (ArgumentException) { return true; }
    }
}
