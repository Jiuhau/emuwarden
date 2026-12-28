using System.Net;
using static EmuWarden.Native;

namespace EmuWarden;

/// <summary>
/// 看有没有操作不经过管家，只记不拦：
/// 1. 厂商命令行（ldconsole、mumu-cli 等）的动作，靠看新出现的进程；
/// 2. 本机另外起的 adb 服务；
/// 3. 直接连管家的内部 adb 端口或模拟器自己的 adb 端口。
/// 后两样只看得到扫描那一刻还在的，一闪而过的会漏。
/// </summary>
sealed class BypassWatch : IDisposable
{
    // 厂商命令行最快几十毫秒就退出，隔久了抓不到；只列进程号、只查新出现的，一轮约 0.1 毫秒
    const int ProcessScanMs = 50, ServerScanMs = 30_000;

    static readonly HashSet<string> VendorTools = new(StringComparer.OrdinalIgnoreCase)
        { "ldconsole.exe", "dnconsole.exe", "ld.exe", "mumu-cli.exe", "MuMuManager.exe" };

    readonly EmuConfig _cfg;
    readonly DeviceManager _mgr;
    readonly Func<int[]> _extraPorts;
    readonly CancellationTokenSource _stop = new();
    readonly HashSet<(int Pid, long Birth, int Port)> _seenConnections = new();
    readonly Dictionary<(int Port, int Pid), int> _askedServers = new();

    internal Func<int, string> NameOf = ProcInfo.NameOf;
    internal Func<int, ProcInfo> ReadProcess = pid => ProcInfo.Read(pid, deep: true);
    internal Func<int, ClientIdentity> Identify;
    internal AdbPortSetup Ports;

    public BypassWatch(EmuConfig cfg, DeviceManager mgr, Func<int[]> extraPorts)
    {
        (_cfg, _mgr, _extraPorts) = (cfg, mgr, extraPorts);
        Identify = pid => IdentityResolver.FromPid(pid, 0, _mgr.FindExplicitLeasesForLineage);
        Ports = AdbPortSetup.FromSystem();
        Ports.Listeners = () => _mgr.Listens;
    }

    public void Start()
    {
        new Thread(WatchProcesses) { IsBackground = true, Name = "vendor-tools" }.Start();
        _ = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    await Task.Delay(ServerScanMs, _stop.Token).ConfigureAwait(false);
                    try { ScanServers(); }
                    catch (Exception e) { Log.Error("查看别的 adb 服务出错", e); }
                }
            }
            catch (OperationCanceledException) { }
        });
    }

    // ================= 厂商命令行 =================

    void WatchProcesses()
    {
        var pids = new int[8192];
        HashSet<int> known = null, current = new();
        var fresh = new List<int>();
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                if (EnumProcesses(pids, pids.Length * 4, out int needed))
                {
                    current.Clear();
                    fresh.Clear();
                    for (int i = 0; i < needed / 4; i++)
                    {
                        current.Add(pids[i]);
                        if (known != null && !known.Contains(pids[i])) fresh.Add(pids[i]);
                    }
                    (known, current) = (current, known ?? new());
                    foreach (int pid in fresh) OnNewProcess(pid);
                }
            }
            catch (Exception e) { Log.Error("查看厂商命令行出错", e); }
            Thread.Sleep(ProcessScanMs);
        }
    }

    internal void OnNewProcess(int pid)
    {
        if (pid <= 4 || NameOf(pid) is not { } name || !VendorTools.Contains(name)) return;
        if (ReadProcess(pid) is not { CmdLine: not null } process) return;
        // ld.exe 也是常见的链接器名字，只认模拟器目录里的
        if (name.Equals("ld.exe", StringComparison.OrdinalIgnoreCase) && !UnderEmulatorDir(process.Path)) return;

        var op = new Operation();
        Classifier.Describe(op, process);
        if (op.Quiet) return;   // 查询
        var who = Identify(pid);
        if (who is { IsInternal: true }) return;   // 管家自己、模拟器自己开的

        string device = op.EmuIndex >= 0 ? $"{op.EmuHint}:{op.EmuIndex}" : null;
        string by = Who(who, device, process.Name, pid);
        if (op.Action is "启动模拟器" or "关闭模拟器" or "重启模拟器") _mgr.NoteVendorPower(op.EmuHint, op.EmuIndex, by);
        else _mgr.NoteBypass(device, by, $"用 {Path.GetFileNameWithoutExtension(process.Name)} {op.Action}");
    }

    static bool UnderEmulatorDir(string path) =>
        AppPaths.Current.LdPlayerDir is { } dir && path?.StartsWith(Path.TrimEndingDirectorySeparator(dir) + "\\", StringComparison.OrdinalIgnoreCase) == true;

    string Who(ClientIdentity who, string device, string process, int pid) =>
        who == null ? $"没认出是谁（{process} {pid}）" : (device == null ? who : who.For(device)).FormatWho();

    // ================= 直连端口 =================

    internal void OnConnections(ConnRow[] rows)
    {
        var listens = _mgr.Listens;
        var alive = new HashSet<(int, long, int)>();
        int upstream = listens.FirstOrDefault(l => l.Port == _cfg.UpstreamPort).Pid;
        foreach (var row in rows)
        {
            // 管家自己，和替管家连模拟器的上游 adb 服务
            if (row.Pid <= 4 || row.Pid == Environment.ProcessId || row.Pid == upstream) continue;
            string device = null, where;
            if (row.RemotePort == _cfg.UpstreamPort) where = $"直接连了管家的内部 adb 端口 {row.RemotePort}";
            else if ((device = EmulatorOf(listens, row)) != null) where = $"直接连了模拟器的 adb 端口 {row.RemotePort}";
            else continue;

            string name = NameOf(row.Pid);
            if (name == null || Classifier.IsEmulatorSelf(name)) continue;
            var key = (row.Pid, _mgr.StampOf(row.Pid)?.Birth ?? 0, row.RemotePort);
            alive.Add(key);
            if (_seenConnections.Contains(key)) continue;
            // 认不出来的多半已经退出，也可能就是管家自己刚跑完的 adb，不能赖给别人
            if (Identify(row.Pid) is not { IsInternal: false } who) continue;
            _mgr.NoteBypass(device, Who(who, device, name, row.Pid), $"{where}（{name}）");
        }
        _seenConnections.Clear();
        _seenConnections.UnionWith(alive);
    }

    /// <summary>这条连接连的是不是某台模拟器的 adb 端口；不是返回 null。模拟器进程还开着别的端口，那些不算。</summary>
    string EmulatorOf(ListenRow[] listens, ConnRow row)
    {
        int port = row.RemotePort;
        bool ld = port is >= 5555 and < 5555 + 128 && port % 2 == 1;            // 雷电 5555、5557…；MuMu 也可能用 5555
        bool mumu = port == 7555 || port is >= 16384 and < 16384 + 32 * 64 && port % 32 == 0;
        if (!ld && !mumu) return null;
        string host = new IPAddress(row.RemoteAddr).ToString();
        if (TargetResolver.FindListener(listens, host, port) is not { } owner || !Classifier.IsEmulatorSelf(NameOf(owner.Pid))) return null;
        return _mgr.ResolveDeviceKeyBySerial($"{host}:{port}");
    }

    // ================= 另起的 adb 服务 =================

    internal void ScanServers()
    {
        var own = new HashSet<int>(_extraPorts()) { _cfg.GatewayPort, _cfg.UpstreamPort };
        var listening = _mgr.Listens.Select(l => (l.Port, l.Pid)).ToHashSet();
        foreach (var gone in _askedServers.Keys.Where(k => !listening.Contains(k)).ToList()) _askedServers.Remove(gone);

        const int done = 3;   // 问过三次都不说 adb 协议的不再问；认出来的记一次就够
        bool Ask(int port, int pid)
        {
            int times = _askedServers.GetValueOrDefault((port, pid));
            if (times >= done) return false;
            _askedServers[(port, pid)] = times + 1;
            return true;
        }
        foreach (var (port, pid) in Ports.OtherServers(own, Ask))
        {
            _askedServers[(port, pid)] = done;
            var who = Identify(pid);
            _mgr.NoteBypass(null, Who(who, null, NameOf(pid) ?? "adb", pid), $"端口 {port} 上另有 adb 服务，连它的命令不经过管家");
        }
    }

    public void Dispose() => _stop.Cancel();
}
