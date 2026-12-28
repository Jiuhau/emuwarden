using System.Diagnostics;

namespace EmuWarden;

/// <summary>
/// 清掉死了没退干净的 MuMu。MuMu 被别的程序从外面结束时，主进程会卡在等自己的后台服务（MuMuNxSVC）回话：
/// 窗口没了、adb 列表里还写着在线、mumu-cli 查什么都不回，也开不了机。一台活着的都没有时，结束那个服务它就能退掉。
/// </summary>
static class MuMuLeftover
{
    const string Device = "MuMuNxDevice", Service = "MuMuNxSVC";

    /// <summary>没有要清的或清好了返回 null，清不掉返回原因。正常退出也会有一瞬间像这样，先等一会儿再动手。</summary>
    public static string Clear() => AppPaths.Current.Instance != null ? null : Clear(Find, Kill, 5000, 10000);

    internal static string Clear(Func<string, List<(int Pid, bool Exited)>> find, Action<int> kill, int graceMs, int waitMs)
    {
        bool Stuck() => find(Device).Any(p => p.Exited);
        if (!Stuck() || Gone(graceMs)) return null;
        var devices = find(Device);
        string pids = string.Join("、", devices.Where(p => p.Exited).Select(p => p.Pid));
        if (devices.Any(p => !p.Exited))
            return "上次的 MuMu 没退干净，要清掉它得先关掉另外开着的 MuMu";
        foreach (var (pid, _) in find(Service)) kill(pid);
        bool gone = Gone(waitMs);
        Log.Line($"电源 MuMu：上次的主进程（{pids}）死了没退干净，结束了它的后台服务，{(gone ? "已经退掉" : "还是没退掉")}");
        return gone ? null : "上次的 MuMu 没退干净，结束它的后台服务也清不掉，要重启电脑";

        bool Gone(int ms)
        {
            var clock = Stopwatch.StartNew();
            while (Stuck())
            {
                if (clock.ElapsedMilliseconds >= ms) return false;
                Thread.Sleep(100);
            }
            return true;
        }
    }

    static List<(int Pid, bool Exited)> Find(string name)
    {
        var found = new List<(int, bool)>();
        foreach (var p in Process.GetProcessesByName(name))
            using (p) found.Add((p.Id, ExitWatch.HasExited(p.Id)));
        return found;
    }

    static void Kill(int pid)
    {
        try { using var p = Process.GetProcessById(pid); p.Kill(); }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Log.Line($"电源 MuMu：结束后台服务 {pid} 没成：{e.Message}");
        }
    }
}
