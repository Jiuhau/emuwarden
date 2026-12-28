using System.Net;
using System.Net.Sockets;
using System.Text;
using EmuWarden;

/// <summary>
/// 临时端口上的假服务。默认说 adb 协议：host:version 回版本号，host:kill 就退出。
/// adb: false 装成别的程序；obeysKill: false 给假上游用，网关收工时不跟着退。
/// </summary>
sealed class FakeAdb : IDisposable
{
    readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    readonly CancellationTokenSource _stop = new();
    public int Port { get; }
    public List<string> Requests { get; } = new();
    public bool Stopped => _stop.IsCancellationRequested;

    readonly bool _obeysKill;
    /// <summary>host:devices-l 的回答。</summary>
    public string Devices = "";
    /// <summary>以它开头的服务收下后一直不回。</summary>
    public string HangOn;
    /// <summary>这些服务回 OKAY 之后再回这串字节（装成 exec: 的输出），然后断开。</summary>
    public Dictionary<string, byte[]> Answers = new();

    public FakeAdb(bool adb = true, bool obeysKill = true)
    {
        _obeysKill = obeysKill;
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(async () =>
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    _ = Task.Run(() => Serve(client, adb));
                }
            }
            catch (Exception) { }
        });
    }

    async Task Serve(TcpClient client, bool adb)
    {
        using (client)
        {
            try
            {
                var ns = client.GetStream();
                if (!adb)
                {
                    await ns.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 400 Bad Request\r\n\r\n"), _stop.Token);
                    return;
                }
                while (await AdbProtocol.ReadPacketAsync(ns, _stop.Token) is { } service)
                {
                    lock (Requests) Requests.Add(service);
                    if (service == "host:kill") { if (_obeysKill) Dispose(); return; }
                    if (service == "host:version") { await ns.WriteAsync(Encoding.ASCII.GetBytes("OKAY00040029"), _stop.Token); return; }
                    if (service == "host:devices-l")
                    {
                        await ns.WriteAsync(Encoding.ASCII.GetBytes($"OKAY{Devices.Length:x4}{Devices}"), _stop.Token);
                        return;
                    }
                    if (HangOn != null && service.StartsWith(HangOn)) await Task.Delay(Timeout.Infinite, _stop.Token);
                    await ns.WriteAsync(Encoding.ASCII.GetBytes("OKAY"), _stop.Token);
                    if (Answers.TryGetValue(service, out var answer))
                    {
                        await ns.WriteAsync(answer, _stop.Token);
                        await ns.FlushAsync(_stop.Token);
                        client.Client.Shutdown(SocketShutdown.Send);
                        return;
                    }
                    if (service == "sync:") { await ServeSync(ns); return; }
                    if (!service.StartsWith("host:transport")) return;
                }
            }
            catch (Exception) { }
        }
    }

    /// <summary>sync 通道里收到的原始字节。</summary>
    public MemoryStream SyncData { get; } = new();

    async Task ServeSync(NetworkStream ns)
    {
        var buf = new byte[4096];
        int n;
        while ((n = await ns.ReadAsync(buf, _stop.Token)) > 0)
        {
            lock (SyncData) SyncData.Write(buf, 0, n);
            if (n >= 8 && Encoding.ASCII.GetString(buf, n - 8, 4) == "DONE")
                await ns.WriteAsync(Encoding.ASCII.GetBytes("OKAY\0\0\0\0"), _stop.Token);
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        try { _listener.Stop(); } catch { }
    }
}
