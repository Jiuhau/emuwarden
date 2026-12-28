namespace EmuWarden;

/// <summary>隔离实例的配置会碰到真东西，不启动。</summary>
sealed class IsolationException(string message) : InvalidOperationException(message);

/// <summary>
/// 隔离实例（paths.json 写了 Instance，冒烟用）和测试程序的边界：只碰沙盒目录里的假模拟器。
/// 沙盒是环境变量 EMUWARDEN_SANDBOX，或 paths.json 的 Sandbox：管家经资源管理器打开，拿不到环境变量。
///
/// 起因：2026-12-25 一个测试实例的 MuMuDir 指错了，程序自己去注册表找到真的 MuMu，用真 adb 连上了别人正在用的模拟器。
/// 所以这里只有「都写明、都在沙盒里」才放行，缺一样就不启动，不往别处找。正式的管家完全不受影响。
/// Python 那边是同一套，见 emuwarden_paths.py。
/// </summary>
static class Isolation
{
    /// <summary>主程序不是 EmuWarden 本身，也就是测试程序在引用它。</summary>
    public static readonly bool TestHost = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name != "EmuWarden";

    /// <summary>真模拟器的进程名，不能拿来当假的。</summary>
    static readonly string[] RealPlayers = { "dnplayer", "ld9box", "mumu", "nemu", "hd-player", "nox", "memu" };

    /// <summary>启动前的总检查。不是隔离实例什么都不查。</summary>
    /// <param name="real">真在用的位置和真模拟器的目录；测试替换</param>
    public static void Require(AppPaths paths, Func<IEnumerable<string>> real = null)
    {
        if (!paths.Isolated) return;
        void Must(bool ok, string why) { if (!ok) throw new IsolationException("隔离实例没有启动：" + why); }

        Must(paths.Sandbox != null, "paths.json 里没写 Sandbox（沙盒目录）");
        foreach (var place in (real ?? (() => WriteGuard.Places.Concat(AppPaths.RealEmulators())))())
            Must(!Inside(place, paths.Sandbox) && !Inside(paths.Sandbox, place), $"沙盒 {paths.Sandbox} 和真实位置 {place} 重叠");
        Must(paths.Instance != null, "开着沙盒，paths.json 里却没写 Instance，会用到正式那份的管道和退出信号");
        Must(paths.TestEmulatorProcess != null, "没写 TestEmulatorProcess（假模拟器的进程名），会把真模拟器当成自己的");
        Must(!RealPlayers.Any(r => paths.TestEmulatorProcess.StartsWith(r, StringComparison.OrdinalIgnoreCase)),
            $"TestEmulatorProcess 写的 {paths.TestEmulatorProcess} 是真模拟器的进程名");
        foreach (var (name, path) in new[] { ("安装目录", paths.InstallRoot), ("数据目录", paths.DataDir), ("设备锁", paths.LockFile), ("缓存目录", paths.CacheDir) })
            Must(Inside(path, paths.Sandbox), $"{name} {path} 不在沙盒 {paths.Sandbox} 里");
        // 配了却不能用、或在沙盒外面，取目录这一步就会报错
        foreach (var dir in new[] { paths.LdPlayerDir, paths.MuMuDir }.Where(d => d != null))
            foreach (var file in Programs.Select(p => Path.Combine(dir, p)))
                Must(!IsReal(file), $"{file} 是真的，会连上正在用的模拟器。沙盒里只能放假的");
    }

    static readonly string[] Programs = { "adb.exe", "ldconsole.exe", "mumu-cli.exe", @"nx_main\adb.exe", @"nx_main\mumu-cli.exe" };
    static readonly System.Collections.Concurrent.ConcurrentDictionary<(string, long, DateTime), bool> Checked = new();

    /// <summary>
    /// 是不是拷进沙盒的真 adb、真厂商命令行。真 adb 里都有它自己的端口变量名，不管哪来的都认得出；
    /// 厂商命令行和本机装着的逐字节比。
    /// </summary>
    /// <param name="real">真模拟器的目录；测试替换</param>
    internal static bool IsReal(string exe, Func<IEnumerable<string>> real = null)
    {
        var info = new FileInfo(exe);
        if (!info.Exists || info.Length == 0) return false;
        return Checked.GetOrAdd((info.FullName, info.Length, info.LastWriteTimeUtc), _ =>
        {
            byte[] content = File.ReadAllBytes(exe);
            return content.AsSpan().IndexOf("ANDROID_ADB_SERVER_PORT"u8) >= 0 ||
                (real ?? AppPaths.RealEmulators)().SelectMany(d => Programs.Select(p => new FileInfo(Path.Combine(d, p))))
                    .Any(f => f.Exists && f.Length == content.Length && File.ReadAllBytes(f.FullName).AsSpan().SequenceEqual(content));
        });
    }

    /// <summary>端口也要写明自己的：默认值就是正式那份的，会抢走 5037，退出时还会结束正式的上游 adb。</summary>
    public static void RequirePorts(AppPaths paths, EmuConfig cfg)
    {
        if (!paths.Isolated) return;
        foreach (var (name, port) in new[] { ("GatewayPort", cfg.GatewayPort), ("UpstreamPort", cfg.UpstreamPort), ("WebPort", cfg.WebPort) })
            if (port is 5037 or 15037 or 6820 || port is >= 5554 and <= 5682 or 7555 or >= 16384 and < 16384 + 32 * 64)
                throw new IsolationException($"隔离实例没有启动：config.json 要写明自己的 {name}，{port} 是正式的管家或真模拟器用的");
    }

    /// <summary>要跑的 adb、厂商命令行、Herdr：开着沙盒时必须在里面。</summary>
    public static void CheckProgram(string exe, AppPaths paths = null)
    {
        paths ??= AppPaths.Current;
        if (paths.Isolated && (paths.Sandbox == null || !Inside(exe, paths.Sandbox)))
            throw new IsolationException($"隔离实例要运行 {exe}，不在沙盒 {paths.Sandbox ?? "（没设）"} 里，没有运行");
        if (paths.Isolated && IsReal(exe)) throw new IsolationException($"{exe} 是真的，会连上正在用的模拟器，没有运行");
    }

    /// <summary>这个进程是不是沙盒里的程序。认不出路径的算不是。</summary>
    public static bool OwnsProcess(int pid, AppPaths paths = null) =>
        (paths ?? AppPaths.Current).Sandbox is { } box && ProcInfo.Read(pid, deep: false)?.Path is { } exe && Inside(exe, box);

    /// <summary>
    /// 这个端口能不能用：没人听着，或听着的就是自己、沙盒里的程序。不是隔离实例一律能。
    /// 网关启动会请占着端口的 adb 退出、还会共用端口监听，退出时会结束上游 adb，都不能对着别人的来。
    /// </summary>
    public static bool MayUsePort(int port, AppPaths paths = null, Func<ListenRow[]> listeners = null)
    {
        paths ??= AppPaths.Current;
        return !paths.Isolated || (listeners ?? ProcessObserver.ReadListeners)().Where(r => r.Port == port)
            .All(r => r.Pid == Environment.ProcessId || OwnsProcess(r.Pid, paths));
    }

    /// <summary>path 在不在 folder 里（或就是它）。路上有联接跟到底再判。</summary>
    public static bool Inside(string path, string folder)
    {
        path = Follow(Path.GetFullPath(path));
        folder = Follow(Path.GetFullPath(folder));
        return path.Equals(folder, StringComparison.OrdinalIgnoreCase) || path.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase);
    }

    static string Follow(string path)
    {
        if (File.Exists(path) && File.ResolveLinkTarget(path, true) is { } real) return Follow(real.FullName);
        for (var dir = new DirectoryInfo(path); dir != null; dir = dir.Parent)
            if (dir.Exists && dir.LinkTarget != null && dir.ResolveLinkTarget(true) is { } target)
                return Follow(Path.TrimEndingDirectorySeparator(target.FullName) + path[dir.FullName.Length..]);
        return Path.TrimEndingDirectorySeparator(path);
    }
}
