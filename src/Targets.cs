using System.Text;
using System.Text.RegularExpressions;
using static EmuWarden.Native;

namespace EmuWarden;

readonly record struct ListenRow(uint Addr, int Port, int Pid);
/// <summary>一条已建立的连接：连到哪个地址端口，发起的是哪个进程。</summary>
readonly record struct ConnRow(uint RemoteAddr, int RemotePort, int Pid);

/// <summary>本机开着哪些模拟器窗口和进程，各是第几台。</summary>
sealed class TargetResolver
{
    // 有界面的模拟器进程（窗口属于它）
    static readonly HashSet<string> WindowProcs = new(StringComparer.OrdinalIgnoreCase)
    {
        "MuMuNxDevice.exe", "MuMuPlayer.exe", "NemuPlayer.exe", "dnplayer.exe", "HD-Player.exe", "Nox.exe", "MEmu.exe",
    };

    public static readonly HashSet<string> ExtraWindowProcs = new(StringComparer.OrdinalIgnoreCase);

    static string _testEmulator;

    /// <summary>隔离实例用：从此只把这个进程名当雷电，真的模拟器进程和窗口一概不看。</summary>
    internal static void UseTestEmulator(string process)
    {
        _testEmulator = process.ToLowerInvariant();
        WindowProcs.Clear();
    }

    public sealed class EmuWindow
    {
        public IntPtr Hwnd;
        public int Pid;
        public string Proc;   // 进程名
        public string Kind;   // mumu / ld / other
        public int Index;     // 第几个实例（不知道就是 -1）
        public string Name;   // MuMu / 雷电模拟器-1 …
    }

    List<EmuWindow> _cache = new();
    DateTime _cacheAt = DateTime.MinValue;
    // 输入钩子、界面和网关几个线程都会查；普通字典撞上会抛异常，抛在钩子回调里整个管家就没了
    readonly System.Collections.Concurrent.ConcurrentDictionary<int, (string name, string cmd)> _procCache = new();
    DateTime _procCacheAt = DateTime.Now;

    public List<EmuWindow> Windows(bool fresh = false)
    {
        if (!fresh && (DateTime.Now - _cacheAt).TotalMilliseconds < 1500) return _cache;
        if ((DateTime.Now - _procCacheAt).TotalSeconds > 60) { _procCache.Clear(); _procCacheAt = DateTime.Now; }
        var found = new Dictionary<int, (EmuWindow w, long area)>();
        var title = new StringBuilder(256);
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out int pid);
            var (name, cmd) = ProcOf(pid);
            if (name == null || !(WindowProcs.Contains(name) || ExtraWindowProcs.Contains(name))) return true;
            if (!IsWindowVisible(h) || GetWindow(h, GW_OWNER) != IntPtr.Zero) return true;
            if ((GetWindowLong(h, GWL_EXSTYLE) & WS_EX_TOOLWINDOW) != 0) return true;
            title.Clear();
            GetWindowText(h, title, 256);
            if (title.Length == 0) return true;
            long area;
            if (IsIconic(h)) area = 1;
            else
            {
                GetWindowRect(h, out RECT r);
                if (r.Width < 120 || r.Height < 120) return true;
                area = (long)r.Width * r.Height;
            }
            if (found.TryGetValue(pid, out var old) && old.area >= area) return true;
            found[pid] = (Make(h, pid, name, cmd, title.ToString()), area);
            return true;
        }, IntPtr.Zero);
        _cache = found.Values.Select(v => v.w).ToList();
        _cacheAt = DateTime.Now;
        return _cache;
    }

    // MuMu 实例名是 MuMuPlayer-<版本>-<序号>（如 MuMuPlayer-15.0-0），序号取最后一段。
    // 取错成版本号 15 时：0 号被当成 15 号，关的时候 --vmindex 15 关了个空还报「已关」
    static readonly Regex MuMuVm = new(@"--vm\s+""?[^\s""]*-(\d+)(?![\d.])");
    static readonly Regex LdTitleIdx = new(@"-(\d+)$");
    static readonly Regex LdCmdIdx = new(@"\bindex=(\d+)");

    static EmuWindow Make(IntPtr h, int pid, string proc, string cmd, string title)
    {
        var w = new EmuWindow { Hwnd = h, Pid = pid, Proc = proc, Index = -1, Name = title };
        string p = proc.ToLowerInvariant();
        if (p.StartsWith("mumu") || p.StartsWith("nemu"))
        {
            w.Kind = "mumu";
            var m = MuMuVm.Match(cmd ?? "");
            if (m.Success) w.Index = int.Parse(m.Groups[1].Value);
            w.Name = w.Index >= 0 ? $"MuMu #{w.Index}" : "MuMu";
        }
        else if (p == "dnplayer.exe")
        {
            w.Kind = "ld";
            // 序号看命令行里的 index=N；改过名的实例（比如改叫 dev 的）标题里没有序号，光看标题会三台一起亮
            var m = LdCmdIdx.Match(cmd ?? "");
            if (!m.Success) m = LdTitleIdx.Match(title);
            w.Index = m.Success ? int.Parse(m.Groups[1].Value) : 0;
        }
        else w.Kind = "other";
        return w;
    }

    (string name, string cmd) ProcOf(int pid)
    {
        if (_procCache.TryGetValue(pid, out var v)) return v;
        string name = ProcInfo.NameOf(pid);
        if (_testEmulator != null && name != null && !Isolation.OwnsProcess(pid)) name = null;
        string cmd = name != null && (WindowProcs.Contains(name) || name.Contains("Headless", StringComparison.OrdinalIgnoreCase))
            ? ProcInfo.CmdLineOf(pid) : null;
        v = (name, cmd);
        if (_procCache.Count > 4000) _procCache.Clear();
        _procCache[pid] = v;
        return v;
    }

    public static string KeyOf(EmuWindow w) =>
        w.Kind == "ld" ? $"ld:{w.Index}" : w.Kind == "mumu" ? $"mumu:{w.Index}"
        : ExtraWindowProcs.Contains(w.Proc) ? $"test:{w.Pid}"   // 测试用的假模拟器（--extra-proc）
        : "w:" + w.Hwnd;

    static readonly Regex LdHeadlessIdx = new(@"leidian(\d+)", RegexOptions.IgnoreCase);

    /// <summary>
    /// 找正在运行但没有可见顶层窗口的雷电/MuMu 进程（如后台计划任务拉起、最小化到托盘）。
    /// </summary>
    public List<EmuWindow> FindRunningProcesses()
    {
        var pids = new int[8192];
        if (!EnumProcesses(pids, pids.Length * 4, out int needed)) return new();
        int count = needed / 4;
        var map = new Dictionary<string, EmuWindow>();
        for (int i = 0; i < count; i++)
        {
            int pid = pids[i];
            if (pid <= 4) continue;
            string name = ProcInfo.NameOf(pid);
            if (name == null) continue;
            string lower = name.ToLowerInvariant();
            // 名字对上还要在自己的沙盒里：别的隔离实例的假模拟器也不看
            if (_testEmulator != null && (lower != _testEmulator || !Isolation.OwnsProcess(pid))) continue;
            if (lower == (_testEmulator ?? "dnplayer.exe"))
            {
                string cmd = ProcInfo.CmdLineOf(pid) ?? "";
                var m = LdCmdIdx.Match(cmd);
                int idx = m.Success ? int.Parse(m.Groups[1].Value) : 0;
                map[$"ld:{idx}"] = new EmuWindow { Hwnd = IntPtr.Zero, Pid = pid, Proc = name, Kind = "ld", Index = idx, Name = $"雷电 {idx}" };
            }
            else if (lower.StartsWith("ld9box") && lower.Contains("headless"))
            {
                string cmd = ProcInfo.CmdLineOf(pid) ?? "";
                var m = LdHeadlessIdx.Match(cmd);
                if (!m.Success) continue;
                int idx = int.Parse(m.Groups[1].Value);
                string k = $"ld:{idx}";
                map.TryAdd(k, new EmuWindow { Hwnd = IntPtr.Zero, Pid = pid, Proc = name, Kind = "ld", Index = idx, Name = $"雷电 {idx}" });
            }
            else if (lower is "mumunxdevice.exe" or "mumuplayer.exe" or "nemuplayer.exe")
            {
                string cmd = ProcInfo.CmdLineOf(pid) ?? "";
                var m = MuMuVm.Match(cmd);
                if (!m.Success) continue;
                if (ExitWatch.HasExited(pid)) continue;   // 死了没退干净的不算开着，见 MuMuLeftover
                int idx = int.Parse(m.Groups[1].Value);
                map[$"mumu:{idx}"] = new EmuWindow { Hwnd = IntPtr.Zero, Pid = pid, Proc = name, Kind = "mumu", Index = idx, Name = $"MuMu #{idx}" };
            }
        }
        return map.Values.ToList();
    }

    // Windows 允许 MuMu 监听 127.0.0.1:5555、雷电同时监听 0.0.0.0:5555。
    // 只有目标地址的精确绑定能覆盖通配绑定，其它回环地址不能参与匹配。
    internal static ListenRow? FindListener(ListenRow[] rows, string host, int port)
    {
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) host = "127.0.0.1";
        if (!System.Net.IPAddress.TryParse(host, out var ip) ||
            ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) return null;
        uint want = BitConverter.ToUInt32(ip.GetAddressBytes());
        ListenRow? wildcard = null;
        foreach (var row in rows)
        {
            if (row.Port != port) continue;
            if (row.Addr == want) return row;
            if (row.Addr == 0) wildcard = row;
        }
        return wildcard;
    }

    /// <summary>根据被点的窗口找模拟器（给“模拟鼠标键盘”用）。</summary>
    public EmuWindow WindowOf(IntPtr anyHwnd)
    {
        if (anyHwnd == IntPtr.Zero) return null;
        IntPtr root = GetAncestor(anyHwnd, GA_ROOT);
        GetWindowThreadProcessId(root, out int pid);
        var (name, _) = ProcOf(pid);
        if (name == null || !(WindowProcs.Contains(name) || ExtraWindowProcs.Contains(name))) return null;
        var w = Windows().FirstOrDefault(x => x.Pid == pid) ?? Windows(fresh: true).FirstOrDefault(x => x.Pid == pid);
        return w;
    }
}
