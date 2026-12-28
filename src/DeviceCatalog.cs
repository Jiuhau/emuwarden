using System.Text.RegularExpressions;

namespace EmuWarden;

/// <summary>
/// 现在开着哪些模拟器、adb 地址和设备编号怎么对应。每次都去问系统或厂商命令行，不记占用，也不拿管家的锁；
/// 反过来，拿着管家的锁时也别调它（扫一遍进程要二十多毫秒，查 MuMu 地址更久）。
/// </summary>
sealed class DeviceCatalog
{
    static readonly Regex Key = new(@"^(ld|mumu):(0|[1-9][0-9]{0,3})\z");

    readonly TargetResolver _resolver;
    internal readonly MuMuAddresses MuMu;

    internal Func<List<TargetResolver.EmuWindow>> WindowsOverride;
    internal Func<List<TargetResolver.EmuWindow>> ProcessesOverride;
    /// <summary>本机监听端口表，由后台观测器更新。</summary>
    public volatile ListenRow[] Listens = Array.Empty<ListenRow>();

    public DeviceCatalog(EmuConfig cfg, TargetResolver resolver)
    {
        _resolver = resolver;
        MuMu = new(cfg, () => Running().ToDictionary(r => r.Key, r => r.Value.Pid));
    }

    /// <summary>是不是能管的设备编号（ld:N 或 mumu:N）。</summary>
    public static bool IsKey(string key) => Key.IsMatch(key ?? "");
    /// <summary>测试用的假模拟器（--extra-proc），只在界面和巡检里出现。</summary>
    public static bool IsTest(string key) => key.StartsWith("test:");

    public List<TargetResolver.EmuWindow> Windows(bool fresh) => WindowsOverride != null ? WindowsOverride() : _resolver.Windows(fresh);

    List<TargetResolver.EmuWindow> Processes() => ProcessesOverride != null ? ProcessesOverride() : _resolver.FindRunningProcesses();

    /// <summary>开着的每一台，有窗口的取窗口那份。</summary>
    public Dictionary<string, TargetResolver.EmuWindow> Running(bool fresh = true) =>
        Windows(fresh).Concat(Processes()).GroupBy(TargetResolver.KeyOf).Where(g => IsKey(g.Key) || IsTest(g.Key)).ToDictionary(g => g.Key, g => g.First());

    /// <summary>进程还在跑的雷电 / MuMu。只查看，不记任何活动。</summary>
    public List<string> RunningKeys() => Processes().Select(TargetResolver.KeyOf).Where(IsKey).Distinct().ToList();

    public TargetResolver.EmuWindow Find(string key) =>
        Windows(fresh: true).FirstOrDefault(w => TargetResolver.KeyOf(w) == key) ??
        Processes().FirstOrDefault(w => TargetResolver.KeyOf(w) == key);

    /// <summary>只开着一台时是哪台。</summary>
    public string Single()
    {
        var keys = Running(fresh: false).Keys;
        return keys.Count == 1 ? keys.First() : null;
    }

    public bool AnyRunning() => Running(fresh: false).Keys.Any(IsKey);

    // ================= adb 地址 =================

    /// <summary>这台的 adb 地址，不知道返回 null。</summary>
    /// <param name="running">它现在的窗口或进程，没开着是 null。</param>
    /// <param name="latest">见 <see cref="MuMuAddresses.Of"/>。</param>
    public string SerialOf(string key, TargetResolver.EmuWindow running, bool latest) =>
        string.IsNullOrEmpty(key) ? null
        : key.StartsWith("ld:") && int.TryParse(key[3..], out int index) ? $"127.0.0.2:{5555 + index * 2}"
        : key.StartsWith("mumu:") ? MuMu.Of(key, running?.Pid ?? 0, latest)
        : null;

    /// <summary>adb 地址是哪台模拟器；真机、局域网地址和认不出的返回 null。只有没见过的地址才要等 mumu-cli。</summary>
    public async Task<string> KeyBySerial(string serial)
    {
        if (string.IsNullOrWhiteSpace(serial)) return null;
        var s = serial.Trim();

        // USB 真机或局域网 IP 永远旁路
        if (s.StartsWith("emulator-", StringComparison.OrdinalIgnoreCase))
            return int.TryParse(s["emulator-".Length..], out int console) && console is >= 0 and < 65535
                ? await KeyByPort("127.0.0.1", console + 1).ConfigureAwait(false) : null;
        int colon = s.LastIndexOf(':');
        if (colon <= 0 || !int.TryParse(s[(colon + 1)..], out int port)) return null;
        string host = s[..colon];
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) host = "127.0.0.1";
        return host.StartsWith("127.", StringComparison.Ordinal) ? await KeyByPort(host, port).ConfigureAwait(false) : null;
    }

    async Task<string> KeyByPort(string host, int port)
    {
        var listener = TargetResolver.FindListener(Listens, host, port);
        int ownerPid = listener?.Pid ?? -1;
        // 隔离实例不认沙盒外面的程序在听的端口：那是真模拟器
        if (ownerPid > 0 && AppPaths.Current.Instance != null && !Isolation.OwnsProcess(ownerPid)) return null;
        if (ownerPid > 0)
        {
            var win = Windows(fresh: false).FirstOrDefault(w => w.Pid == ownerPid);
            if (win != null) return TargetResolver.KeyOf(win);

            string name = ProcInfo.NameOf(ownerPid);
            string cmd = ProcInfo.CmdLineOf(ownerPid) ?? "";
            if (name != null && name.Contains("Headless", StringComparison.OrdinalIgnoreCase))
            {
                var m = Regex.Match(cmd, @"leidian(\d+)", RegexOptions.IgnoreCase);
                if (m.Success) return "ld:" + m.Groups[1].Value;
            }
            if (name != null && name.StartsWith("MuMu", StringComparison.OrdinalIgnoreCase))
            {
                var m = Regex.Match(cmd, @"--vm\s+""?[^\s""]*-(\d+)(?![\d.])");
                if (m.Success) return "mumu:" + m.Groups[1].Value;
            }
        }
        // 只对雷电专用地址或其通配监听使用端口规律，避免把其它地址上的 MuMu 当成雷电。
        if ((host == "127.0.0.2" || listener?.Addr == 0) && port >= 5555 && (port - 5555) % 2 == 0)
        {
            int idx = (port - 5555) / 2;
            if (idx >= 0 && idx < 64 && Find("ld:" + idx) != null) return "ld:" + idx;
        }
        return await MuMu.KeyOf($"{host}:{port}").ConfigureAwait(false);
    }
}
