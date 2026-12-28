using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace EmuWarden;

/// <summary>
/// 拿着模拟器主进程的句柄，它没了以后还问得出退出码：分得清是自己崩溃还是被关掉。
/// 开它的那个程序也能一起拿着：Git Bash 的 timeout、kill 只按父进程号找子进程来结束，开模拟器的程序早退了，
/// 进程号再分给别人的命令，模拟器就会被那条命令带走（12-25 的 MuMu）。句柄没放，系统就不会把号再分出去。
/// </summary>
sealed class ExitWatch : IDisposable
{
    readonly SafeProcessHandle _handle, _parent;
    public int Pid { get; }
    /// <summary>拿住了的父进程号；它已经没了、拿不到是 0。</summary>
    internal int ParentPid { get; }

    ExitWatch(int pid, SafeProcessHandle handle, bool parentToo)
    {
        (Pid, _handle) = (pid, handle);
        if (!parentToo || ProcInfo.Read(pid, deep: false) is not { ParentPid: > 4 } self) return;
        var parent = OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, self.ParentPid);
        // 先拿住再核对：比它晚出生的是号已经分给了别人，不是开它的那个
        if (!parent.IsInvalid && ProcInfo.Read(self.ParentPid, deep: false) is { } p && p.CreateTime <= self.CreateTime)
            (_parent, ParentPid) = (parent, self.ParentPid);
        else parent.Dispose();
    }

    /// <summary>打不开（已经没了、没权限）返回 null。</summary>
    /// <param name="parentToo">连开它的那个程序一起拿住。</param>
    public static ExitWatch Open(int pid, bool parentToo = false)
    {
        var h = OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);   // 只要这一项，管理员权限的 MuMu 也打得开
        if (!h.IsInvalid) return new(pid, h, parentToo);
        h.Dispose();
        return null;
    }

    /// <summary>还在跑或问不出返回 null。</summary>
    public uint? ExitCode => GetExitCodeProcess(_handle, out uint code) && code != StillActive ? code : null;
    const uint StillActive = 259;

    /// <summary>退出码是系统异常（c0000005、c0000008…）才算崩溃；被结束、正常退出、Ctrl+C 都不算。</summary>
    public static bool IsCrash(uint? code) => code is { } c && c >> 28 == 0xC && c != 0xC000013A;

    /// <summary>已经退出，但还没从系统里消失。正常只有一瞬间，卡住了会一直这样。</summary>
    public static bool HasExited(int pid)
    {
        using var watch = Open(pid);
        return watch?.ExitCode != null;
    }

    public void Dispose()
    {
        _handle.Dispose();
        _parent?.Dispose();
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")]
    static extern bool GetExitCodeProcess(SafeProcessHandle handle, out uint code);
}

/// <param name="Error">空 = 系统已就绪。</param>
/// <param name="Crashed">模拟器程序自己崩溃了，值得再开一次。</param>
readonly record struct BootResult(string Error, bool Crashed = false);

static class BootWait
{
    /// <summary>等系统就绪。主进程出现过又连着两轮不见，就不再干等。</summary>
    /// <param name="pid">模拟器主进程，没有返回 null。</param>
    public static BootResult Until(int seconds, Func<bool> ready, Func<int?> pid, int pollMs = 1000)
    {
        var until = DateTime.Now.AddSeconds(seconds);
        ExitWatch watch = null;
        bool seen = false;
        int missing = 0;
        try
        {
            while (DateTime.Now < until)
            {
                if (ready()) return default;
                if (pid() is { } p)
                {
                    (seen, missing) = (true, 0);
                    if (watch?.Pid != p)
                    {
                        watch?.Dispose();
                        watch = ExitWatch.Open(p);
                    }
                }
                else if (seen && ++missing >= 2)
                {
                    var code = watch?.ExitCode;
                    return ExitWatch.IsCrash(code)
                        ? new($"模拟器程序刚启动就自己崩溃了（{code:x8}）", true)
                        : new("模拟器还没开好就被关掉了" + (code == null ? "" : $"（退出码 {(int)code}）"));
                }
                Thread.Sleep(pollMs);
            }
        }
        finally { watch?.Dispose(); }
        return new($"启动超时（{seconds} 秒内未等到系统就绪）");
    }
}
