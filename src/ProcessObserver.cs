using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using static EmuWarden.Native;

namespace EmuWarden;

/// <summary>
/// 极轻量后台观测器（每 2 秒低频扫描一次）：
/// 1. 更新本机监听端口表（供序列号→雷电/MuMu 实例映射）；
/// 2. 观察不走 ADB 5037 端口的旁路工具（frida*、scrcpy），登记只读活动以防误关机并点亮气泡；
/// 3. 看远程软件在不在（RustDesk --cm 和配置里的 RemoteProcessNames），决定模拟点击算不算用户本人。
/// 彻底废除旧版 50ms 高频 TCP 表与全进程轮询。
/// </summary>
sealed class ProcessObserver : IDisposable
{
    readonly DeviceManager _mgr;
    readonly CancellationTokenSource _cts = new();
    readonly int[] _pids = new int[8192];
    IntPtr _tcpBuf = Marshal.AllocHGlobal(64 * 1024);
    int _tcpBufSize = 64 * 1024;
    readonly SemaphoreSlim _kick = new(0, 1);
    Task _loop;
    /// <summary>每轮扫到的本机已建立连接，交给绕过记录去看。</summary>
    internal Action<ConnRow[]> OnConnections;

    /// <summary>不等下一轮，尽快再扫一次（刚出现模拟点击时用）。</summary>
    public void Kick()
    {
        try { _kick.Release(); }
        catch (SemaphoreFullException) { }   // 已经叫过了
    }

    /// <summary>
    /// 这个进程算不算远程软件在场。RustDesk 只认受控会话（--cm），常驻服务进程不算，配置也改不了这一条；
    /// 配置里另加的程序按进程名认，写了 Args 的再看命令行。
    /// </summary>
    internal static bool RemoteOf(string name, Func<string> cmdLine, Func<string, Func<string>, bool> configured) =>
        name.Equals("RustDesk.exe", StringComparison.OrdinalIgnoreCase)
            ? (cmdLine() ?? "").Contains("--cm")
            : configured(name, cmdLine);

    public ProcessObserver(DeviceManager mgr)
    {
        _mgr = mgr;
    }

    public void Start()
    {
        _loop = Task.Run(() => LoopAsync(_cts.Token));
    }

    async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                ScanListeners();
                ScanSideTools();
            }
            catch (Exception ex)
            {
                Log.Error("后台观测器异常", ex);
            }
            try
            {
                // 被叫醒也至少隔半秒，连续点击时不至于一直扫
                await Task.Delay(500, ct).ConfigureAwait(false);
                await _kick.WaitAsync(1500, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
        }
    }

    void ScanListeners()
    {
        int size = _tcpBufSize;
        uint r = GetExtendedTcpTable(_tcpBuf, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0);
        if (r == 122)
        {
            Marshal.FreeHGlobal(_tcpBuf);
            _tcpBufSize = size * 2;
            _tcpBuf = Marshal.AllocHGlobal(_tcpBufSize);
            return;
        }
        if (r != 0) return;
        _mgr.Listens = ParseListeners(_tcpBuf);
        OnConnections?.Invoke(ParseConnections(_tcpBuf));
    }

    /// <summary>现读一次监听端口表（启动时用，不等后台那一轮）。</summary>
    internal static ListenRow[] ReadListeners()
    {
        int size = 64 * 1024;
        IntPtr buf = Marshal.AllocHGlobal(size);
        try
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                uint r = GetExtendedTcpTable(buf, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0);
                if (r == 0) return ParseListeners(buf);
                if (r != 122) break;
                size *= 2;
                buf = Marshal.ReAllocHGlobal(buf, size);
            }
            return Array.Empty<ListenRow>();
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    static ListenRow[] ParseListeners(IntPtr buf)
    {
        int n = Marshal.ReadInt32(buf);
        var listens = new List<ListenRow>();
        for (int i = 0; i < n; i++)
        {
            IntPtr row = buf + 4 + i * 24;
            int state = Marshal.ReadInt32(row);
            if (state != MIB_TCP_STATE_LISTEN) continue;
            uint laddr = (uint)Marshal.ReadInt32(row, 4);
            int lport = SwapPort(Marshal.ReadInt32(row, 8));
            int pid = Marshal.ReadInt32(row, 20);
            listens.Add(new ListenRow(laddr, lport, pid));
        }
        return listens.ToArray();
    }

    /// <summary>连到本机回环地址上的已建立连接（发起方那一侧）。</summary>
    static ConnRow[] ParseConnections(IntPtr buf)
    {
        int n = Marshal.ReadInt32(buf);
        var found = new List<ConnRow>();
        for (int i = 0; i < n; i++)
        {
            IntPtr row = buf + 4 + i * 24;
            if (Marshal.ReadInt32(row) != MIB_TCP_STATE_ESTAB) continue;
            uint raddr = (uint)Marshal.ReadInt32(row, 12);
            if ((raddr & 0xFF) != 127) continue;
            found.Add(new(raddr, SwapPort(Marshal.ReadInt32(row, 16)), Marshal.ReadInt32(row, 20)));
        }
        return found.ToArray();
    }

    void ScanSideTools()
    {
        long mark = _mgr.RemoteScanBegin();
        if (!EnumProcesses(_pids, _pids.Length * 4, out int needed)) return;
        int count = needed / 4;
        bool present = false;
        var observed = new List<(ClientIdentity, string, string)>();

        try
        {
            for (int i = 0; i < count; i++)
            {
                int pid = _pids[i];
                if (pid <= 4) continue;
                string name = ProcInfo.NameOf(pid);
                if (name == null) continue;

                present = present || RemoteOf(name, () => ProcInfo.CmdLineOf(pid), AppPaths.Current.IsRemoteProcess);

                bool isFrida = name.StartsWith("frida", StringComparison.OrdinalIgnoreCase);
                bool isScrcpy = name.Equals("scrcpy.exe", StringComparison.OrdinalIgnoreCase);
                bool isPyFrida = false;
                string cmdLine = null;
                if (!isFrida && !isScrcpy && name.StartsWith("python", StringComparison.OrdinalIgnoreCase))
                {
                    cmdLine = ProcInfo.CmdLineOf(pid) ?? "";
                    if (cmdLine.Contains("frida", StringComparison.OrdinalIgnoreCase))
                        isPyFrida = true;
                }

                if (isFrida || isPyFrida || isScrcpy)
                {
                    cmdLine ??= ProcInfo.CmdLineOf(pid) ?? "";
                    string serial = ExtractSerial(cmdLine);
                    string devKey = serial != null ? _mgr.ResolveDeviceKeyBySerial(serial) : null;
                    // 命令行里没写设备（frida -U、scrcpy 不带 -s 等）：只有一台模拟器在跑就记在它头上，
                    // 否则这类旁路工具完全不计活动，人正用着也会被当成空闲关机。
                    devKey ??= _mgr.SingleRunningDeviceKey();
                    if (devKey != null)
                    {
                        var id = IdentityResolver.FromPid(pid, 0, _mgr.FindExplicitLeasesForLineage);
                        if (id != null && !id.IsInternal)
                        {
                            observed.Add((id.For(devKey), isScrcpy ? "投屏中" : "逆向调试中", devKey));
                        }
                    }
                }
            }
        }
        finally { _mgr.RemoteScanEnd(mark, present); }   // 中途出错也要有结论，免得断开后一直算在场

        _mgr.ObservedTools = observed.ToArray();
    }

    static string ExtractSerial(string cmd)
    {
        var m = Regex.Match(cmd, @"(?:-s|--serial|-D|-H)\s+([0-9.:a-zA-Z-]+)");
        if (m.Success) return m.Groups[1].Value;
        var ip = Regex.Match(cmd, @"\b(127\.0\.0\.\d+:\d+|emulator-\d+)\b");
        return ip.Success ? ip.Groups[1].Value : null;
    }

    static int SwapPort(int raw) => ((raw & 0xFF) << 8) | ((raw >> 8) & 0xFF);

    public void Dispose()
    {
        _cts.Cancel();
        try { Marshal.FreeHGlobal(_tcpBuf); } catch { }
        _cts.Dispose();
    }
}
