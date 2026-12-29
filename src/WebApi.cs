using System.Net;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace EmuWarden;

/// <summary>
/// 给中控台插件页的本机只读数据接口：只听 127.0.0.1，只认带令牌的 GET（/health、/emulators）。
/// 和网关、控制面各跑各的：起不来、出错或关掉都只影响这一页。
/// </summary>
sealed class WebApi : IDisposable
{
    public const string TokenFileName = "web-api-token";
    public const string StateFileName = "web-api.json";
    const int MaxHeaderBytes = 8192, MaxClients = 16, PortTries = 10;
    static readonly TimeSpan IoTimeout = TimeSpan.FromSeconds(5);

    readonly TcpListener _listener;
    readonly Func<CancellationToken, Task<string>> _view;
    readonly CancellationTokenSource _stop = new();
    readonly SemaphoreSlim _clients = new(MaxClients);
    readonly byte[] _authorization;

    public int Port { get; }

    WebApi(TcpListener listener, string token, Func<CancellationToken, Task<string>> view)
    {
        _listener = listener;
        _view = view;
        _authorization = Encoding.ASCII.GetBytes("Bearer " + token);
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    /// <summary>起不来返回 null 并记日志，绝不抛给调用方。</summary>
    public static WebApi TryStart(string dataDir, int preferredPort, Func<CancellationToken, Task<string>> view)
    {
        TcpListener listener = null;
        try
        {
            listener = Listen(preferredPort);
            string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            WriteOwnerOnly(Path.Combine(dataDir, TokenFileName), token);
            var api = new WebApi(listener, token, view);
            File.WriteAllText(Path.Combine(dataDir, StateFileName), JsonSerializer.Serialize(new { port = api.Port }));
            if (api.Port != preferredPort) Log.Line($"数据接口端口 {preferredPort} 被占，改用 {api.Port}");
            _ = Task.Run(api.Accept);
            return api;
        }
        catch (Exception ex)
        {
            listener?.Stop();
            Log.Error("数据接口没起来（网关、占用和开关机不受影响）", ex);
            return null;
        }
    }

    /// <summary>上次实际用的端口；没启动过返回 null。</summary>
    public static int? LastPort(string dataDir)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dataDir, StateFileName)));
            return doc.RootElement.GetProperty("port").GetInt32() is > 0 and < 65536 and var port ? port : null;
        }
        catch (Exception) { return null; }
    }

    /// <summary>这次启动的令牌；没有返回 null。</summary>
    public static string Token(string dataDir)
    {
        try { return File.ReadAllText(Path.Combine(dataDir, TokenFileName)).Trim() is { Length: > 0 } token ? token : null; }
        catch (Exception) { return null; }
    }

    static TcpListener Listen(int preferred)
    {
        // 依次试配置的端口和它后面几个，都被占就让系统分一个
        var ports = Enumerable.Range(preferred, preferred > 0 ? PortTries : 0).Where(p => p < 65536).Append(0);
        SocketException last = null;
        foreach (int port in ports)
        {
            var listener = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
            try
            {
                listener.Start();
                return listener;
            }
            catch (SocketException ex) { last = ex; listener.Stop(); }
        }
        throw last;
    }

    /// <summary>先按「只给当前用户」建好空文件再写内容，换名覆盖旧的；权限跟着文件走。</summary>
    internal static void WriteOwnerOnly(string path, string text)
    {
        WriteGuard.Check(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        using (var me = WindowsIdentity.GetCurrent())
            security.AddAccessRule(new FileSystemAccessRule(me.User, FileSystemRights.FullControl, AccessControlType.Allow));
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileInfo(temp).Create(FileMode.CreateNew, FileSystemRights.Write,
                       FileShare.None, 4096, FileOptions.None, security))
                stream.Write(Encoding.ASCII.GetBytes(text));
            MoveOver(temp, path);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    /// <summary>换名覆盖。中控台正读着旧文件的那一瞬间会被拒，等一下再试。</summary>
    internal static void MoveOver(string temp, string path)
    {
        for (int attempt = 1; ; attempt++)
        {
            try { File.Move(temp, path, overwrite: true); return; }
            catch (Exception ex) when (attempt < 10 && ex is IOException or UnauthorizedAccessException) { Thread.Sleep(50); }
        }
    }

    async Task Accept()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
                if (!_clients.Wait(0)) { client.Dispose(); continue; }
                _ = Task.Run(async () =>
                {
                    try { await Serve(client).ConfigureAwait(false); }
                    catch (Exception) { }   // 对方断开、超时：这一个请求作废即可
                    finally { client.Dispose(); _clients.Release(); }
                });
            }
            catch (Exception ex)
            {
                if (_stop.IsCancellationRequested) return;
                Log.Error("数据接口监听异常", ex);
                await Task.Delay(1000).ConfigureAwait(false);
            }
        }
    }

    async Task Serve(TcpClient client)
    {
        // 监听地址已经是回环，这里再核一遍对端
        if (client.Client.RemoteEndPoint is not IPEndPoint peer || !IPAddress.IsLoopback(peer.Address)) return;
        var stream = client.GetStream();
        string head;
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
        {
            timeout.CancelAfter(IoTimeout);
            var buffer = new byte[MaxHeaderBytes];
            int total = 0, end = -1;
            while (end < 0 && total < buffer.Length)
            {
                int got = await stream.ReadAsync(buffer.AsMemory(total), timeout.Token).ConfigureAwait(false);
                if (got == 0) return;
                total += got;
                end = buffer.AsSpan(0, total).IndexOf("\r\n\r\n"u8);
            }
            if (end < 0) return;
            head = Encoding.Latin1.GetString(buffer, 0, end);
        }

        var (status, body) = await Answer(head).ConfigureAwait(false);
        var bytes = Encoding.UTF8.GetBytes(body);
        var header = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status}\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {bytes.Length}\r\n" +
            "Cache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nConnection: close\r\n\r\n");
        using var write = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        write.CancelAfter(IoTimeout);
        await stream.WriteAsync(header, write.Token).ConfigureAwait(false);
        await stream.WriteAsync(bytes, write.Token).ConfigureAwait(false);
    }

    async Task<(string Status, string Body)> Answer(string head)
    {
        var lines = head.Split("\r\n");
        var request = lines[0].Split(' ');
        var headers = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            int colon = line.IndexOf(':');
            if (colon <= 0) continue;
            string name = line[..colon];
            if (!headers.TryGetValue(name, out var values)) headers[name] = values = new();
            values.Add(line[(colon + 1)..].Trim());
        }
        string Single(string name) => headers.TryGetValue(name, out var v) && v.Count == 1 ? v[0] : null;

        // Host 必须写的是本机地址：挡掉把别的域名解析到 127.0.0.1 的网页
        string host = Single("Host");
        if (!string.Equals(host, $"127.0.0.1:{Port}", StringComparison.Ordinal) &&
            !string.Equals(host, $"localhost:{Port}", StringComparison.OrdinalIgnoreCase))
            return ("403 Forbidden", Error("只接受本机地址"));
        if (!CryptographicOperations.FixedTimeEquals(Encoding.Latin1.GetBytes(Single("Authorization") ?? ""), _authorization))
            return ("401 Unauthorized", Error("令牌无效"));
        if (request.Length != 3) return ("400 Bad Request", Error("请求格式无效"));
        if (request[0] != "GET") return ("405 Method Not Allowed", Error("只读接口"));

        switch (request[1].Split('?')[0])
        {
            case "/health":
                return ("200 OK", JsonSerializer.Serialize(new { ok = true, version = AppPaths.Version }));
            case "/emulators":
                // 每个请求各读一次（和中控台自带版一样），手动刷新拿到的一定是点了之后的状态；并发数有上限
                try { return ("200 OK", await _view(_stop.Token).ConfigureAwait(false)); }
                catch (Exception ex)
                {
                    Log.Error("数据接口读状态失败", ex);
                    return ("500 Internal Server Error", Error("读取模拟器状态失败"));
                }
            default:
                return ("404 Not Found", Error("接口不存在"));
        }
    }

    static string Error(string message) => JsonSerializer.Serialize(new { ok = false, error = message });

    public void Dispose()
    {
        _stop.Cancel();
        try { _listener.Stop(); } catch (SocketException) { }
    }
}
