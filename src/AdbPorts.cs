using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace EmuWarden;

/// <summary>
/// 启动时管一次 adb 端口：环境变量把 adb 指到本机别的端口时，网关在那里也听着；
/// 其他端口上已经在跑的 adb 服务只提示。只读环境变量，不改；运行中别人再改不追。
/// </summary>
sealed class AdbPortSetup
{
    internal static readonly string[] Variables = { "ANDROID_ADB_SERVER_PORT", "ADB_SERVER_SOCKET", "ANDROID_ADB_SERVER_ADDRESS" };

    internal Func<string, EnvironmentVariableTarget, string> ReadEnv;
    internal Func<ListenRow[]> Listeners;
    internal Func<int, string> NameOf;
    internal Func<int, string> CmdLineOf;
    /// <summary>这个（端口, 进程）是不是冒烟测试起的 adb 服务；是就当没看见。</summary>
    internal Func<int, int, bool> OwnedByTest = (_, _) => false;

    public static AdbPortSetup FromSystem() => new()
    {
        ReadEnv = Environment.GetEnvironmentVariable,
        Listeners = ProcessObserver.ReadListeners,
        NameOf = ProcInfo.NameOf,
        CmdLineOf = ProcInfo.CmdLineOf,
        OwnedByTest = TestInstances.OwnsAdb,
    };

    /// <summary>环境变量指到的一处。Problem 非空表示管家接不了。</summary>
    internal readonly record struct Target(IPAddress Address, int Port, string Setting, string Problem);

    /// <summary>
    /// 分三种视角读：本进程、新开的程序会拿到的（用户级盖系统级）、只有系统级的（服务）。
    /// 同一视角里照 adb 自己的规矩：ADB_SERVER_SOCKET 优先于地址加端口。
    /// </summary>
    internal List<Target> Targets()
    {
        string Read(string name, EnvironmentVariableTarget scope) =>
            ReadEnv(name, scope) is { } v && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;

        var views = new Func<string, string>[]
        {
            n => Read(n, EnvironmentVariableTarget.Process),
            n => Read(n, EnvironmentVariableTarget.User) ?? Read(n, EnvironmentVariableTarget.Machine),
            n => Read(n, EnvironmentVariableTarget.Machine),
        };
        var found = new List<Target>();
        foreach (var get in views)
        {
            Target t;
            if (get("ADB_SERVER_SOCKET") is { } socket) t = ParseSocket(socket);
            else
            {
                string port = get("ANDROID_ADB_SERVER_PORT"), host = get("ANDROID_ADB_SERVER_ADDRESS");
                if (port == null && host == null) continue;
                t = Parse(host ?? "", port ?? "5037",
                    port != null ? "ANDROID_ADB_SERVER_PORT=" + port : "ANDROID_ADB_SERVER_ADDRESS=" + host);
            }
            if (!found.Any(f => f.Problem == null ? t.Problem == null && f.Port == t.Port && f.Address.Equals(t.Address)
                                                  : f.Setting == t.Setting))
                found.Add(t);
        }
        return found;
    }

    static Target ParseSocket(string value)
    {
        string setting = "ADB_SERVER_SOCKET=" + value;
        if (!value.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase))
            return new(null, 0, setting, $"{setting} 不是管家认得的写法，用它的 adb 命令不经过管家。删掉这个变量即可。");
        string rest = value[4..];
        int colon = rest.LastIndexOf(':');
        return colon < 0 ? Parse("", rest, setting) : Parse(rest[..colon].Trim('[', ']'), rest[(colon + 1)..], setting);
    }

    static Target Parse(string host, string portText, string setting)
    {
        if (!int.TryParse(portText, out int port) || port is <= 0 or > 65535)
            return new(null, 0, setting, $"{setting} 里的端口看不懂，用它的 adb 命令不经过管家。删掉这个变量即可。");
        IPAddress ip = null;
        if (host.Length == 0 || host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) ip = IPAddress.Loopback;
        else if (IPAddress.TryParse(host, out var parsed)) ip = parsed;
        if (ip == null || !IPAddress.IsLoopback(ip))
            return new(null, port, setting, $"{setting} 不是本机回环地址，用它的 adb 命令不经过管家。删掉这个变量即可。");
        if (ip.AddressFamily != AddressFamily.InterNetwork)
            return new(null, port, setting, $"{setting} 指向 IPv6 回环，管家只听 IPv4。改用 127.0.0.1 或删掉这个变量。");
        return new(ip, port, setting, null);
    }

    /// <summary>这个端口在本机回环上是不是已经有人听着（含通配监听）。</summary>
    internal static bool Occupied(IPAddress ip, int port) =>
        IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(e => e.Port == port &&
            (e.Address.Equals(ip) || e.Address.Equals(IPAddress.Any) || e.Address.Equals(IPAddress.IPv6Any)));

    /// <summary>
    /// 听着这个端口的是不是本机的 adb 进程。端口转发、SSH 隧道那头也会回 adb 协议，
    /// 对它发 kill 会把别的机器上的服务结束掉。
    /// </summary>
    internal bool HeldByLocalAdb(int port)
    {
        var pids = Listeners().Where(r => r.Port == port).Select(r => r.Pid).Distinct().ToList();
        return pids.Count > 0 && pids.All(pid => NameOf(pid)?.Contains("adb", StringComparison.OrdinalIgnoreCase) == true);
    }

    /// <summary>那头是不是 adb 服务：问一句 host:version，只有 adb 协议会回 OKAY。</summary>
    internal static bool SpeaksAdb(IPAddress ip, int port, int timeoutMs = 700)
    {
        try
        {
            using var c = new TcpClient();
            if (!c.ConnectAsync(ip, port).Wait(timeoutMs)) return false;
            var s = c.GetStream();
            s.ReadTimeout = s.WriteTimeout = timeoutMs;
            s.Write("000chost:version"u8);
            var head = new byte[4];
            s.ReadExactly(head);
            return head.AsSpan().SequenceEqual("OKAY"u8);
        }
        catch (Exception) { return false; }
    }

    /// <summary>
    /// 除掉 ownPorts 所在的进程，本机还有哪些 adb 服务在监听。命令行里写了端口就只问那一个，
    /// 免得把探测发进它开的端口转发里。
    /// </summary>
    /// <param name="ask">要不要去问这个（端口, 进程）；反复巡检时跳过问过的。</param>
    internal List<(int Port, int Pid)> OtherServers(ICollection<int> ownPorts, Func<int, int, bool> ask = null)
    {
        var rows = Listeners();
        var own = rows.Where(r => ownPorts.Contains(r.Port)).Select(r => r.Pid).ToHashSet();
        var found = new List<(int, int)>();
        foreach (var group in rows.Where(r => !own.Contains(r.Pid) && !ownPorts.Contains(r.Port)).GroupBy(r => r.Pid))
        {
            if (NameOf(group.Key)?.Contains("adb", StringComparison.OrdinalIgnoreCase) != true) continue;
            var m = Regex.Match(CmdLineOf(group.Key) ?? "", @"(?:^|\s)(?:-P\s*|-L\s+tcp:(?:[^\s""]*:)?)(\d+)");
            int declared = m.Success && int.TryParse(m.Groups[1].Value, out int p) ? p : 0;
            foreach (var row in group)
            {
                if (declared != 0 && row.Port != declared) continue;
                var ip = row.Addr == 0 ? IPAddress.Loopback : new IPAddress(row.Addr);
                if (OwnedByTest(row.Port, group.Key)) continue;
                if (IPAddress.IsLoopback(ip) && ask?.Invoke(row.Port, group.Key) != false && SpeaksAdb(ip, row.Port)) found.Add((row.Port, group.Key));
            }
        }
        return found;
    }

    /// <summary>管家自己调 adb 时去掉这几个变量，免得被带到别的端口或别的机器上。</summary>
    internal static void Scrub(ProcessStartInfo psi)
    {
        foreach (var name in Variables) psi.Environment.Remove(name);
    }
}
