using System.Globalization;
using System.Net.Sockets;
using System.Text;

namespace EmuWarden;

/// <summary>
/// ADB smart-socket 协议编解码与安全读写分类器。
/// </summary>
static class AdbProtocol
{
    public static async Task<string> ReadPacketAsync(Stream stream, CancellationToken ct)
    {
        var lenBuf = new byte[4];
        if (!await ReadExactAsync(stream, lenBuf, 0, 4, ct).ConfigureAwait(false))
            return null;
        string hex = Encoding.ASCII.GetString(lenBuf);
        if (!int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int len) || len < 0 || len > 1024 * 1024)
            throw new InvalidDataException($"ADB 帧长度无效: {hex}");
        if (len == 0) return string.Empty;
        var body = new byte[len];
        if (!await ReadExactAsync(stream, body, 0, len, ct).ConfigureAwait(false))
            throw new EndOfStreamException("ADB 帧体未读完整");
        return Encoding.UTF8.GetString(body);
    }

    public static async Task WritePacketAsync(Stream stream, string payload, CancellationToken ct)
    {
        byte[] body = Encoding.UTF8.GetBytes(payload);
        byte[] header = Encoding.ASCII.GetBytes(body.Length.ToString("x4", CultureInfo.InvariantCulture));
        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        if (body.Length > 0)
            await stream.WriteAsync(body, ct).ConfigureAwait(false);
    }

    public static async Task<string> ReadStatusAsync(Stream stream, CancellationToken ct)
    {
        var status = new byte[4];
        if (!await ReadExactAsync(stream, status, 0, 4, ct).ConfigureAwait(false))
            return null;
        return Encoding.ASCII.GetString(status);
    }

    public static async Task WriteFailAsync(Stream stream, string message, CancellationToken ct)
    {
        byte[] msg = Encoding.UTF8.GetBytes(message ?? "rejected");
        byte[] prefix = Encoding.ASCII.GetBytes("FAIL" + msg.Length.ToString("x4", CultureInfo.InvariantCulture));
        await stream.WriteAsync(prefix, ct).ConfigureAwait(false);
        if (msg.Length > 0)
            await stream.WriteAsync(msg, ct).ConfigureAwait(false);
    }

    public static async Task<bool> ReadExactAsync(Stream stream, byte[] buf, int offset, int count, CancellationToken ct)
    {
        int readTotal = 0;
        while (readTotal < count)
        {
            int n = await stream.ReadAsync(buf.AsMemory(offset + readTotal, count - readTotal), ct).ConfigureAwait(false);
            if (n == 0) return false;
            readTotal += n;
        }
        return true;
    }

    public static bool IsHostCommand(string service) =>
        service.StartsWith("host:", StringComparison.OrdinalIgnoreCase) ||
        service.StartsWith("host-", StringComparison.OrdinalIgnoreCase);

    // host-serial:127.0.0.2:5555:get-state 里的第一个冒号仍然属于 TCP 序列号。
    internal static int HostSerialEnd(string service)
    {
        int sep = service.IndexOf(':', "host-serial:".Length);
        if (sep < 0) return -1;
        int next = service.IndexOf(':', sep + 1);
        return next > sep && ushort.TryParse(service.AsSpan(sep + 1, next - sep - 1), out _) ? next : sep;
    }

    /// <summary>
    /// 这条服务是不是在开一条直通设备的通道（tcp、本地套接字、端口转发）。照常放行、不占位，只记谁开了哪条；不是就返回 null。
    /// </summary>
    internal static string ChannelOf(string service)
    {
        string s = service;
        if (IsHostCommand(service))
        {
            if (!AdbTarget.TryParse(service, out var target) || target.Command == null) return null;
            s = target.Command;
        }
        else if (s.StartsWith("reverse:", StringComparison.OrdinalIgnoreCase))
        {
            s = s["reverse:".Length..];
            return s.StartsWith("forward:", StringComparison.OrdinalIgnoreCase) ? "反向转发 " + Pair(s) : null;
        }
        else if (!s.StartsWith("forward:", StringComparison.OrdinalIgnoreCase))
            return new[] { "tcp:", "localabstract:", "localreserved:", "localfilesystem:", "jdwp:" }
                .Any(p => s.StartsWith(p, StringComparison.OrdinalIgnoreCase)) ? s : null;
        return s.StartsWith("forward:", StringComparison.OrdinalIgnoreCase) ? "端口转发 " + Pair(s) : null;

        static string Pair(string forward)
        {
            string rest = forward["forward:".Length..];
            if (rest.StartsWith("norebind:", StringComparison.OrdinalIgnoreCase)) rest = rest["norebind:".Length..];
            return rest.Replace(";", " → ");
        }
    }

    /// <summary>对选定设备上的服务请求分类：ReadOnly / ForegroundWrite / HostGlobal。</summary>
    public static (AccessClass Access, string ActionLabel) Classify(string service)
    {
        if (string.IsNullOrEmpty(service))
            return (AccessClass.HostGlobal, "连接");

        // Host 级别指令
        if (IsHostCommand(service))
        {
            if (service.Equals("host:kill", StringComparison.OrdinalIgnoreCase))
                return (AccessClass.HostGlobal, "kill-server");
            if (service.StartsWith("host:disconnect", StringComparison.OrdinalIgnoreCase))
                return (AccessClass.ForegroundWrite, "断开设备");
            if (AdbTarget.TryParse(service, out var target) && target.Command is { } sub &&
                (sub.StartsWith("forward:", StringComparison.OrdinalIgnoreCase) ||
                 sub.StartsWith("killforward", StringComparison.OrdinalIgnoreCase) ||
                 sub is "get-state" or "get-serialno" or "get-devpath" or "features" or "status"))
                return (AccessClass.ReadOnly, sub.StartsWith("forward") ? "端口转发" : "查询状态");
            return (AccessClass.HostGlobal, "查询设备列表");
        }

        // 设备通道指令
        if (service.StartsWith("framebuffer:", StringComparison.OrdinalIgnoreCase))
            return (AccessClass.ReadOnly, "截图");

        if (service.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase) ||
            service.StartsWith("localabstract:", StringComparison.OrdinalIgnoreCase) ||
            service.StartsWith("jdwp:", StringComparison.OrdinalIgnoreCase))
            return (AccessClass.ReadOnly, "调试/端口连接");

        if (service.StartsWith("reverse:", StringComparison.OrdinalIgnoreCase))
            return (AccessClass.ReadOnly, "反向转发");

        if (service.StartsWith("root:", StringComparison.OrdinalIgnoreCase) ||
            service.StartsWith("unroot:", StringComparison.OrdinalIgnoreCase))
            return (AccessClass.ForegroundWrite, "切换 root");

        if (service.StartsWith("reboot:", StringComparison.OrdinalIgnoreCase))
            return (AccessClass.ForegroundWrite, "重启设备");

        if (service.StartsWith("remount:", StringComparison.OrdinalIgnoreCase))
            return (AccessClass.ForegroundWrite, "重新挂载");

        if (service.StartsWith("abb_exec:", StringComparison.OrdinalIgnoreCase) ||
            service.StartsWith("abb:", StringComparison.OrdinalIgnoreCase))
        {
            // abb_exec:package\0install\0… 等同于 cmd package install …，参数用 \0 隔开
            var argv = service[(service.IndexOf(':') + 1)..].Split('\0', ' ');
            return ShellCommands.Classify(["cmd", .. argv]) == AccessClass.ReadOnly
                ? (AccessClass.ReadOnly, "查询应用")
                : (AccessClass.ForegroundWrite, "安装/管理应用");
        }

        if (service.StartsWith("shell", StringComparison.OrdinalIgnoreCase) ||
            service.StartsWith("exec:", StringComparison.OrdinalIgnoreCase))
        {
            int colon = service.IndexOf(':');
            string cmd = colon >= 0 ? service[(colon + 1)..].Trim() : "";
            if (string.IsNullOrEmpty(cmd))
                return (AccessClass.ForegroundWrite, "交互 shell");
            var (access, action) = ShellCommands.Classify(cmd);
            return (access, Classifier.WithAppName(action, cmd));
        }

        if (service.Equals("sync:", StringComparison.OrdinalIgnoreCase))
        {
            // sync 动词需等客户端发出第一个 4 字节包才能最终定性
            return (AccessClass.ReadOnly, "文件同步");
        }

        return (AccessClass.ForegroundWrite, "设备控制");
    }

    // sync 通道的帧 ID 都是 4 字节：v1 是 STAT/LIST/SEND/RECV，v2 是 STA2/LST2/LIS2/SND2/RCV2。
    // （旧代码里的 "LSTAT" 有 5 个字符，永远匹配不上，已去掉。）
    public static (AccessClass Access, string ActionLabel) ClassifySyncVerb(string verb4) => verb4 switch
    {
        "STAT" or "STA2" or "LST2" or "LIST" or "LIS2" or "RECV" or "RCV2" => (AccessClass.ReadOnly, "拉取/查文件"),
        "SEND" or "SND2" => (AccessClass.ForegroundWrite, "推送文件"),
        _ => (AccessClass.ForegroundWrite, "同步文件"),
    };

    /// <summary>命令帧后面跟一个路径负载（长度就是帧头后 4 字节）；DONE/QUIT 等没有。</summary>
    public static bool SyncVerbHasPath(string verb4) =>
        verb4 is "STAT" or "STA2" or "LST2" or "LIST" or "LIS2" or "RECV" or "RCV2" or "SEND" or "SND2";
}

enum TargetKind { Serial, Id, Any, Local, Usb }

/// <summary>一条 host 服务指的是哪台设备。Command 非空 = 直接对这台做的查询、转发或断开（host-serial:… 这类），空 = 只是选定设备。</summary>
readonly record struct AdbTarget(TargetKind Kind, string Value, string Command)
{
    public static bool TryParse(string service, out AdbTarget target)
    {
        AdbTarget? found = service switch
        {
            "host:transport-any" or "host:tport:any" => new(TargetKind.Any, null, null),
            "host:transport-local" or "host:tport:local" => new(TargetKind.Local, null, null),
            "host:transport-usb" or "host:tport:usb" => new(TargetKind.Usb, null, null),
            _ => After("host:transport-id:") is { } id ? new(TargetKind.Id, id, null)
                : After("host:transport:") is { } serial ? new(TargetKind.Serial, serial, null)
                : After("host:tport:serial:") is { } tport ? new(TargetKind.Serial, tport, null)
                : After("host:disconnect:") is { } gone ? Disconnect(gone)
                : After("host-local:") is { } local ? new(TargetKind.Local, null, local)
                : After("host-usb:") is { } usb ? new(TargetKind.Usb, null, usb)
                : After("host-transport-id:") is { } rest && rest.IndexOf(':') is > 0 and var at ? new(TargetKind.Id, rest[..at], rest[(at + 1)..])
                : service.StartsWith("host:forward:", StringComparison.OrdinalIgnoreCase) ? new(TargetKind.Any, null, service["host:".Length..])
                : service.StartsWith("host-serial:", StringComparison.OrdinalIgnoreCase) && AdbProtocol.HostSerialEnd(service) is var end && end > "host-serial:".Length
                    ? new(TargetKind.Serial, service["host-serial:".Length..end], service[(end + 1)..])
                : null,
        };
        target = found ?? default;
        return found != null;

        // 不写地址是把网络连着的全断开；只写主机时 adb 按 5555 端口算
        static AdbTarget Disconnect(string address) => address == "" ? new(TargetKind.Local, null, "disconnect")
            : new(TargetKind.Serial, address.Contains(':') || address.StartsWith("emulator-") ? address : address + ":5555", "disconnect");

        string After(string prefix) => service.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? service[prefix.Length..] : null;
    }
}
