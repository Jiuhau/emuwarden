using System.Diagnostics;
using System.Text;

namespace EmuWarden;

/// <summary>
/// 跑一条厂商命令行或 adb，等它结束，到时限就结束它。会卡几秒，所以拿着管家的锁时不能调用：
/// 先放开锁跑完，再进锁核对这期间有没有变。
/// </summary>
static class ExternalCommand
{
    /// <summary>进程退出后，它留下的子进程可能还拿着输出管道；最多再等这么久收输出。</summary>
    const int DrainMs = 1000;

    public static (int code, string output) Run(string exe, string args, int timeoutMs) => Run(exe, args, timeoutMs, null);

    /// <param name="launched">命令一起来就告诉它的进程号。</param>
    public static (int code, string output) Run(string exe, string args, int timeoutMs, Action<int> launched, bool stdoutOnly = false)
    {
        Isolation.CheckProgram(exe);
        var psi = new ProcessStartInfo(exe, args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(exe),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = stdoutOnly ? Encoding.Latin1 : Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        if (args.StartsWith("-P ", StringComparison.Ordinal)) AdbPortSetup.Scrub(psi);   // 直连上游的 adb
        using var p = Process.Start(psi);
        if (p == null) return (-1, "");
        launched?.Invoke(p.Id);
        var err = p.StandardError.ReadToEndAsync();
        var outp = p.StandardOutput.ReadToEndAsync();
        if (!p.WaitForExit(timeoutMs)) { try { p.Kill(); } catch { } return (-1, "超时"); }
        Task.WhenAll(outp, err).Wait(DrainMs);
        if (stdoutOnly)
        {
            if (!outp.IsCompletedSuccessfully) return (-1, "输出未读完");
            // list2 的实例名可能是 UTF-8 或 GBK。先保留原字节，沿用 Python 端的解码顺序。
            var bytes = Encoding.Latin1.GetBytes(outp.Result);
            try { return (p.ExitCode, new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF')); }
            catch (DecoderFallbackException)
            {
                return (p.ExitCode, CodePagesEncodingProvider.Instance.GetEncoding(936).GetString(bytes));
            }
        }
        return (p.ExitCode, (outp.IsCompletedSuccessfully ? outp.Result : "") + (err.IsCompletedSuccessfully ? err.Result : ""));
    }
}
