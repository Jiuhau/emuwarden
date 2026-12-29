using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using static EmuWarden.Native;

namespace EmuWarden;

/// <summary>
/// ADB 5037 智能网关：
/// 接管 127.0.0.1:5037，把真实 adb.exe 托管在 127.0.0.1:15037。
/// 每个到达连接按 TCP 表瞬时识别客户端 PID 与 Herdr 窗口，进行协议级读写分类与门禁控制。
/// 启动时环境变量把 adb 指到本机别的端口的话，那个端口上也监听，走同一套门禁。
/// </summary>
sealed class AdbGateway : IDisposable
{
    readonly EmuConfig _cfg;
    readonly DeviceManager _mgr;
    readonly CancellationTokenSource _cts = new();
    TcpListener _listener;
    readonly List<(TcpListener Listener, IPAddress Address, int Port)> _extra = new();
    readonly List<string> _warnings = new();
    Task _acceptLoop;
    Task _upstreamWatch;
    volatile bool _disposed;

    public bool IsListening { get; private set; }
    public string LastError { get; private set; }

    public AdbGateway(EmuConfig cfg, DeviceManager mgr)
    {
        _cfg = cfg;
        _mgr = mgr;
        Reconnect = new UpstreamReconnect(cfg, mgr.RunningDeviceKeys, _cts.Token);
        StartUpstreamServer = LaunchAdbServer;
        if (!Isolation.TestHost) Shots = BuildShots();
    }

    /// <summary>雷电截图改走厂商接口。测试里换成自己的；隔离实例和测试程序默认没有。</summary>
    internal VendorScreencap Shots;

    VendorScreencap BuildShots()
    {
        string ldDir = null;
        try { ldDir = AppPaths.Current.LdPlayerDir; } catch (Exception ex) { Log.Error("找雷电目录失败", ex); }
        return new VendorScreencap(_cfg, new LdFrames(ldDir), DisplaySizeAsync)
        {
            FindInstance = _mgr.FindInstance,
            NoteFrame = _mgr.NoteVendorFrame,
        };
    }

    /// <summary>问设备 0 号屏现在多大。自己开一条到上游的连接，不经过门禁（这会儿已经鉴过权了）。</summary>
    async Task<(int W, int H)?> DisplaySizeAsync(string deviceKey, CancellationToken ct)
    {
        if (_mgr.SerialOf(deviceKey) is not { } serial) return null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(4000);
        try
        {
            using var up = await ConnectUpstreamAsync(limit.Token).ConfigureAwait(false);
            var stream = up.GetStream();
            await AdbProtocol.WritePacketAsync(stream, "host:transport:" + serial, limit.Token).ConfigureAwait(false);
            if (await AdbProtocol.ReadStatusAsync(stream, limit.Token).ConfigureAwait(false) != "OKAY") return null;
            await AdbProtocol.WritePacketAsync(stream, "exec:dumpsys window displays", limit.Token).ConfigureAwait(false);
            if (await AdbProtocol.ReadStatusAsync(stream, limit.Token).ConfigureAwait(false) != "OKAY") return null;
            var text = new MemoryStream();
            var buf = new byte[8192];
            int n;
            while (text.Length < 512 * 1024 && (n = await stream.ReadAsync(buf, limit.Token).ConfigureAwait(false)) > 0)
                text.Write(buf, 0, n);
            return VendorScreencap.ParseDisplaySize(Encoding.UTF8.GetString(text.GetBuffer(), 0, (int)text.Length));
        }
        catch (Exception e) when (e is IOException or SocketException or InvalidDataException or OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>不设就不看环境变量、不扫别的 adb 服务（测试和隔离实例）。</summary>
    internal AdbPortSetup PortSetup;
    /// <summary>哪些 adb 命令没经过管家、怎么改。启动时定下。</summary>
    public IReadOnlyList<string> Warnings => _warnings;
    internal int[] ExtraPorts => _extra.Select(e => e.Port).ToArray();

    internal UpstreamReconnect Reconnect { get; }
    internal Action StartUpstreamServer;
    bool _reconnectPending = true;   // 管家刚启动或刚拉起过上游服务，端口一通就补 connect

    public void Start()
    {
        if (!_cfg.EnableGateway) return;

        // 隔离实例：端口已经被外面的程序占着就停在这里，不共用，也不去请它退出
        if (new[] { _cfg.GatewayPort, _cfg.UpstreamPort }.FirstOrDefault(p => !Isolation.MayUsePort(p)) is > 0 and var taken)
        {
            LastError = $"端口 {taken} 被沙盒外程序占用";
            Log.Line($"[警告] 隔离实例：{LastError}，网关没有启动");
            return;
        }

        // 一个 adb.exe 都没有、上游端口也没人接时不抢网关端口：抢过来只会让本机原来能用的 adb 也断掉
        if (string.IsNullOrEmpty(_cfg.PreferredAdbExe) && !IsPortBound(_cfg.UpstreamPort))
        {
            LastError = "未找到模拟器自带的 adb.exe";
            Log.Line($"[警告] {LastError}，网关不接管 {_cfg.GatewayPort}");
            return;
        }

        // 1. 先确保真实上游 adb.exe 在 UpstreamPort 启动好
        EnsureUpstreamAsync().Wait();

        // 2. 如果有旧的 adb.exe 占着 GatewayPort (5037)，先发 host:kill 请它退让
        if (IsPortBound(_cfg.GatewayPort))
        {
            TryKillServerOnPort(_cfg.GatewayPort);
            for (int i = 0; i < 20 && IsPortBound(_cfg.GatewayPort); i++)
                Thread.Sleep(100);
        }

        try
        {
            _listener = new TcpListener(IPAddress.Loopback, _cfg.GatewayPort);
            _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _listener.Start(256);
            IsListening = true;
            Log.Line($"ADB 网关已在 127.0.0.1:{_cfg.GatewayPort} 启动（上游 127.0.0.1:{_cfg.UpstreamPort}）");
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            Log.Error($"ADB 网关监听 {_cfg.GatewayPort} 失败", ex);
            return;
        }

        _acceptLoop = Task.Run(() => AcceptLoopAsync(_listener, _cfg.GatewayPort, _cts.Token));
        _upstreamWatch = Task.Run(() => WatchUpstreamAsync(_cts.Token));

        if (PortSetup == null) return;
        try
        {
            TakeEnvironmentPorts();
            WarnOtherServers();
        }
        catch (Exception ex) { Log.Error("核对 adb 端口失败", ex); }
        _mgr.ExtraGatewayPorts = ExtraPorts;
        _mgr.AdbPortWarnings = _warnings.ToArray();
    }

    // ================= 启动时管好 adb 端口 =================

    void Warn(string text)
    {
        _warnings.Add(text);
        Log.Line("[警告] " + text);
    }

    void TakeEnvironmentPorts()
    {
        foreach (var t in PortSetup.Targets())
        {
            if (t.Problem != null) Warn(t.Problem);
            else if (t.Port == _cfg.UpstreamPort)
                Warn($"{t.Setting} 指向管家的内部端口，adb 命令会绕过管家。请删除该环境变量，或在 config.json 中修改 UpstreamPort。");
            else if (t.Port != _cfg.GatewayPort || !t.Address.Equals(IPAddress.Loopback))
                ListenAlso(t);
        }
    }

    void ListenAlso(AdbPortSetup.Target t)
    {
        string how = $"adb 命令未经过管家。请删除该环境变量（或改为 {_cfg.GatewayPort}），或释放端口后重启管家。";
        if (AdbPortSetup.Occupied(t.Address, t.Port))
        {
            if (!PortSetup.HeldByLocalAdb(t.Port) || !AdbPortSetup.SpeaksAdb(t.Address, t.Port))
            {
                Warn($"{t.Setting}：端口 {t.Port} 被其他程序占用，{how}");
                return;
            }
            // 和 5037 一样：请原来的 adb 服务退让
            TryKillServerOnPort(t.Port, t.Address);
            for (int i = 0; i < 20 && AdbPortSetup.Occupied(t.Address, t.Port); i++)
                Thread.Sleep(100);
            if (AdbPortSetup.Occupied(t.Address, t.Port))
            {
                Warn($"{t.Setting}：端口 {t.Port} 上的 adb 服务未退出，{how}");
                return;
            }
        }
        try
        {
            var listener = new TcpListener(t.Address, t.Port);
            listener.Start(256);
            _extra.Add((listener, t.Address, t.Port));
            _ = Task.Run(() => AcceptLoopAsync(listener, t.Port, _cts.Token));
            Log.Line($"ADB 网关同时监听 {t.Address}:{t.Port}（{t.Setting}）");
        }
        catch (Exception ex)
        {
            Log.Error($"ADB 网关监听 {t.Address}:{t.Port} 失败", ex);
            Warn($"{t.Setting}：端口 {t.Port} 无法监听，{how}");
        }
    }

    void WarnOtherServers()
    {
        var own = new HashSet<int>(ExtraPorts) { _cfg.GatewayPort, _cfg.UpstreamPort };
        foreach (var (port, pid) in PortSetup.OtherServers(own))
            Warn($"端口 {port} 上另有 adb 服务（进程 {pid}），连它的命令不经过管家。结束它，或让用它的程序改回 {_cfg.GatewayPort}。");
    }

    async Task AcceptLoopAsync(TcpListener listener, int port, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception ex)
            {
                Log.Error("ADB 网关 Accept 异常", ex);
                await Task.Delay(100, ct).ConfigureAwait(false);
                continue;
            }
            _ = Task.Run(() => HandleConnectionAsync(client, port, ct), ct);
        }
    }

    async Task HandleConnectionAsync(TcpClient client, int listenPort, CancellationToken ct)
    {
        using (client)
        {
            client.NoDelay = true;
            var remoteEp = client.Client.RemoteEndPoint as IPEndPoint;
            int clientPort = remoteEp?.Port ?? 0;

            // 事件驱动瞬时反查发起客户端 PID 与身份（如果连自己网关的进程正是本进程，说明是同进程测试，视为外部测试客户端）
            int pid = clientPort > 0 ? LookupClientPid(clientPort, listenPort) : 0;
            ClientIdentity caller = IdentifyClient?.Invoke(pid) ?? (pid > 0 && pid != Environment.ProcessId
                // 认不出来（进程读不到或已退出）绝不能当成内部调用：门禁对空身份是直接放行的，
                // 那样短命的 adb.exe 就能无视占用随便写。这里兜成「未知调用方」，照样受管。
                ? IdentityResolver.FromPid(pid, 0, _mgr.FindExplicitLeasesForLineage)
                    ?? new ClientIdentity
                    {
                        Kind = ActorKind.Other,
                        ActorKey = "unknown:" + pid,
                        DisplayName = "未知调用方",
                        ClientStamp = new ProcessStamp(pid, 1),
                        OwnerStamp = new ProcessStamp(pid, 1),
                    }
                : new ClientIdentity
                {
                    Kind = ActorKind.Test,
                    ActorKey = "test:" + pid,
                    DisplayName = "测试客户端",
                    OwnerStamp = new ProcessStamp(pid > 0 ? pid : Environment.ProcessId, 1),
                });

            using var connection = CancellationTokenSource.CreateLinkedTokenSource(ct);
            ct = connection.Token;
            _ = WatchClientAsync(caller, connection);

            using var clientStream = client.GetStream();
            TcpClient upstream = null;
            NetworkStream upStream = null;
            string selectedSerial = null;
            string selectedDeviceKey = null;

            try
            {
                while (!ct.IsCancellationRequested)
                {
                    string service = await AdbProtocol.ReadPacketAsync(clientStream, ct).ConfigureAwait(false);
                    if (service == null) break;

                    // 拦截 adb kill-server：网关托管期间不许随便把全局服务杀掉
                    if (service.Equals("host:kill", StringComparison.OrdinalIgnoreCase))
                    {
                        if (caller != null && caller.IsInternal)
                        {
                            // EmuWarden 自身放行
                        }
                        else
                        {
                            await AdbProtocol.WriteFailAsync(clientStream, "已由 EmuWarden 统一托管 ADB 网关，禁止执行 kill-server", ct).ConfigureAwait(false);
                            break;
                        }
                    }

                    // 识别目标：-s 设备号、-t 编号、不写设备号，或 host-serial:… 这类直接带目标的查询
                    if (AdbTarget.TryParse(service, out var target))
                    {
                        var (serial, key) = await ResolveTargetAsync(target, service, ct).ConfigureAwait(false);
                        if (target.Command != "disconnect" || key == AdbAccess.UnknownTarget) (selectedSerial, selectedDeviceKey) = (serial, key);
                        else if (key != null && _mgr.IsRunning(key))
                        {
                            if (_mgr.RefuseDisconnect(caller, key) is { } refused)
                            {
                                await AdbProtocol.WriteFailAsync(clientStream, refused, ct).ConfigureAwait(false);
                                break;
                            }
                            selectedDeviceKey = null;   // 已经判过，下面直接转发
                        }
                        // 断开的不是开着的模拟器时，前面选定过的那台照旧管着
                    }

                    // 确保连接上游 adb server
                    if (upstream == null)
                    {
                        upstream = await ConnectUpstreamAsync(ct).ConfigureAwait(false);
                        upStream = upstream.GetStream();
                    }

                    var (access, actionLabel) = AdbProtocol.Classify(service);

                    // 1. 如果是 host 命令（含 transport 切换、devices、version、host-serial 查询等）
                    if (AdbProtocol.IsHostCommand(service))
                    {
                        bool trackClient = IsDeviceScopedHostCommand(service);
                        if (trackClient && selectedDeviceKey != null && access is AccessClass.ForegroundWrite or AccessClass.ReadOnly)
                        {
                            var auth = await AuthorizeAsync(caller, selectedDeviceKey, access, actionLabel, clientStream, ct, service, selectedSerial).ConfigureAwait(false);
                            if (auth == null) break;
                            if (!auth.Allowed)
                            {
                                await AdbProtocol.WriteFailAsync(clientStream, auth.RejectReason, ct).ConfigureAwait(false);
                                break;
                            }
                            _mgr.NoteChannel(caller, selectedDeviceKey, service);
                            try
                            {
                                bool closeAfter = await ForwardHostExchangeAsync(service, clientStream, upStream, ct).ConfigureAwait(false);
                                if (closeAfter) break;
                            }
                            finally
                            {
                                _mgr.EndAdbCall(selectedDeviceKey, access, auth.LeaseToken, actionLabel);
                            }
                        }
                        else
                        {
                            bool closeAfter = await ForwardHostExchangeAsync(service, clientStream, upStream, ct).ConfigureAwait(false);
                            if (closeAfter) break;
                        }
                        continue;
                    }

                    // 2. 如果是 sync: 文件传输协议：先转发 sync: 握手，再逐帧定性（adb push 会先 STAT 再 SEND，只看首帧会放跑写入）
                    if (service.Equals("sync:", StringComparison.OrdinalIgnoreCase) && selectedDeviceKey != null)
                    {
                        await AdbProtocol.WritePacketAsync(upStream, service, ct).ConfigureAwait(false);
                        string upStatus = await AdbProtocol.ReadStatusAsync(upStream, ct).ConfigureAwait(false);
                        if (upStatus == null) break;
                        if (upStatus != "OKAY")
                        {
                            await RelayErrorStatusAsync(upStatus, upStream, clientStream, ct).ConfigureAwait(false);
                            break;
                        }
                        await clientStream.WriteAsync(Encoding.ASCII.GetBytes("OKAY"), ct).ConfigureAwait(false);
                        await clientStream.FlushAsync(ct).ConfigureAwait(false);

                        await PumpSyncSessionAsync(caller, selectedDeviceKey, clientStream, upStream, ct).ConfigureAwait(false);
                        break;
                    }

                    // 3. 普通设备服务通道（shell / exec / framebuffer / tcp / root / reboot / abb_exec ...）
                    if (selectedDeviceKey != null)
                    {
                        var auth = await AuthorizeAsync(caller, selectedDeviceKey, access, actionLabel, clientStream, ct, service, selectedSerial).ConfigureAwait(false);
                        if (auth == null) break;
                        if (!auth.Allowed)
                        {
                            await AdbProtocol.WriteFailAsync(clientStream, auth.RejectReason, ct).ConfigureAwait(false);
                            break;
                        }
                        _mgr.NoteChannel(caller, selectedDeviceKey, service);
                        try
                        {
                            // 雷电的简单截图改走厂商接口；换不成（或这次要先学原始帧头）就照常转发，一个字节都还没回出去
                            var shots = Shots;
                            bool learning = false;
                            if (shots != null && selectedDeviceKey != AdbAccess.UnknownTarget && VendorScreencap.TryParse(service, out var shot))
                            {
                                if (await shots.TryServeAsync(selectedDeviceKey, shot, clientStream, ct).ConfigureAwait(false)) break;
                                learning = shots.WantsLayout(selectedDeviceKey, shot);
                            }
                            await AdbProtocol.WritePacketAsync(upStream, service, ct).ConfigureAwait(false);
                            if (learning)
                                await RelayLearningAsync(selectedDeviceKey, clientStream, upStream, ct).ConfigureAwait(false);
                            else
                                await RelayBidirectionalAsync(clientStream, upStream, ct).ConfigureAwait(false);
                        }
                        finally
                        {
                            _mgr.EndAdbCall(selectedDeviceKey, access, auth.LeaseToken, actionLabel);
                        }
                        break;
                    }

                    // 4. 真机（USB / 局域网 IP）或未选中具体受管设备：全透明直通
                    await AdbProtocol.WritePacketAsync(upStream, service, ct).ConfigureAwait(false);
                    await RelayBidirectionalAsync(clientStream, upStream, ct).ConfigureAwait(false);
                    break;
                }
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (SocketException) { }
            catch (Exception ex)
            {
                Log.Error("ADB 网关会话异常", ex);
            }
            finally
            {
                upstream?.Dispose();
            }
        }
    }

    /// <summary>
    /// 鉴权。因人工暂停被挡、用户又正在看本调用方的申请时，先不回失败，挂着连接等结果（最长就是申请的时限），
    /// 出结果后重新鉴权一次（这次不再弹申请）。返回 null = 等的时候对方断开了。
    /// </summary>
    async Task<AdbAuthResult> AuthorizeAsync(ClientIdentity caller, string deviceKey, AccessClass access,
        string actionLabel, NetworkStream client, CancellationToken ct, string service = null, string serial = null)
    {
        var auth = _mgr.AuthorizeAdb(caller, deviceKey, access, actionLabel, service, serial);
        if (auth.Waiting is not { } consent) return auth;

        bool gone = false;
        try
        {
            long limit = _mgr.ConsentWaitLimit();
            while (!(gone = PeerGone(client.Socket)) && _mgr.IsConsentPending(consent) && Environment.TickCount64 < limit)
                await Task.Delay(100, ct).ConfigureAwait(false);
        }
        finally { _mgr.LeaveConsent(consent, gone ? "发起命令已断开" : "不再等待"); }
        return gone ? null : _mgr.AuthorizeAdb(caller, deviceKey, access, actionLabel, service, serial, askUser: false);
    }

    /// <summary>对方是不是已经断开。不读数据：adb push 这时已经把文件内容发过来排着队了。</summary>
    static bool PeerGone(Socket socket)
    {
        try
        {
            if (!socket.Poll(0, SelectMode.SelectRead)) return false;
            if (socket.Available == 0) return true;
            // 还有没读的数据时看不出对方关没关，查连接状态
            return !IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections().Any(c =>
                c.State == TcpState.Established && c.LocalEndPoint.Equals(socket.LocalEndPoint) && c.RemoteEndPoint.Equals(socket.RemoteEndPoint));
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException) { return true; }
    }

    async Task<TcpClient> ConnectUpstreamAsync(CancellationToken ct)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                var up = new TcpClient { NoDelay = true };
                await up.ConnectAsync(IPAddress.Loopback, _cfg.UpstreamPort, ct).ConfigureAwait(false);
                return up;
            }
            catch (SocketException) when (attempt == 0)
            {
                await EnsureUpstreamAsync().WaitAsync(ct).ConfigureAwait(false);
                await Task.Delay(250, ct).ConfigureAwait(false);
            }
        }
        var finalUp = new TcpClient { NoDelay = true };
        await finalUp.ConnectAsync(IPAddress.Loopback, _cfg.UpstreamPort, ct).ConfigureAwait(false);
        return finalUp;
    }

    /// <summary>
    /// 转发单条 host 命令的响应：
    /// - track-devices 属于长连接流，持续双向转发直至断开；
    /// - host:transport:* / host:tport:* 成功则保持连接进入下一条设备服务（tport 额外带 8 字节 transport_id）；
    /// - 其他 host 命令返回单包结果或无长度流（如 version/devices/get-state），透传后可复用或结束。
    /// </summary>
    async Task<bool> ForwardHostExchangeAsync(string service, NetworkStream client, NetworkStream upstream, CancellationToken ct)
    {
        await AdbProtocol.WritePacketAsync(upstream, service, ct).ConfigureAwait(false);
        string status = await AdbProtocol.ReadStatusAsync(upstream, ct).ConfigureAwait(false);
        if (status == null) return true;

        if (status != "OKAY")
        {
            await RelayErrorStatusAsync(status, upstream, client, ct).ConfigureAwait(false);
            return true;
        }

        await client.WriteAsync(Encoding.ASCII.GetBytes("OKAY"), ct).ConfigureAwait(false);

        if (service.StartsWith("host:transport", StringComparison.OrdinalIgnoreCase))
        {
            return false; // 保持连接，客户端随后发 shell:/sync: 等服务请求
        }
        if (service.StartsWith("host:tport:", StringComparison.OrdinalIgnoreCase))
        {
            // host:tport:serial:<serial> 在 OKAY 之后紧跟 8 字节 little-endian transport_id
            var idBuf = new byte[8];
            if (!await AdbProtocol.ReadExactAsync(upstream, idBuf, 0, 8, ct).ConfigureAwait(false))
                return true;
            await client.WriteAsync(idBuf, ct).ConfigureAwait(false);
            return false;
        }

        // track-devices / forward: 等长连接或带帧响应直接交由双向流转发至自然关闭
        await RelayBidirectionalAsync(client, upstream, ct).ConfigureAwait(false);
        return true;
    }

    static async Task RelayErrorStatusAsync(string status, NetworkStream upstream, NetworkStream client, CancellationToken ct)
    {
        await client.WriteAsync(Encoding.ASCII.GetBytes(status), ct).ConfigureAwait(false);
        await upstream.CopyToAsync(client, ct).ConfigureAwait(false);
    }

    static async Task WriteSyncFailAsync(NetworkStream client, string message, CancellationToken ct)
    {
        byte[] msg = Encoding.UTF8.GetBytes(message ?? "rejected");
        byte[] pkt = new byte[8 + msg.Length];
        Encoding.ASCII.GetBytes("FAIL").CopyTo(pkt, 0);
        BitConverter.TryWriteBytes(pkt.AsSpan(4, 4), (uint)msg.Length);
        msg.CopyTo(pkt, 8);
        await client.WriteAsync(pkt, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 逐帧代理一次 sync: 会话。
    /// adb push 的真实时序是「先 STAT 查目标，再在同一条通道上 SEND 推送」，
    /// 旧实现只定性首个动词就整条对接上游，写入因此完全绕过门禁。
    /// 这里对客户端发来的每个命令帧单独定性：只读帧登记一次只读活动（整条会话期间有效），
    /// 写入帧（SEND/SND2）每次单独鉴权，被拒就在 sync 通道内回标准 FAIL 帧。
    /// 上游回包不需要解析，单向原样回传。
    /// </summary>
    async Task PumpSyncSessionAsync(ClientIdentity caller, string deviceKey, NetworkStream clientStream, NetworkStream upStream, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = linked.Token;
        var down = Task.Run(async () =>
        {
            try { await upStream.CopyToAsync(clientStream, 65536, token).ConfigureAwait(false); }
            catch { }
            finally { linked.Cancel(); }
        }, token);

        AdbAuthResult readAuth = null;
        string readLabel = null;
        var head = new byte[8];
        try
        {
            while (!token.IsCancellationRequested)
            {
                if (!await AdbProtocol.ReadExactAsync(clientStream, head, 0, 8, token).ConfigureAwait(false))
                    break;
                string verb = Encoding.ASCII.GetString(head, 0, 4);
                uint arg = BitConverter.ToUInt32(head, 4);

                if (verb == "QUIT")
                {
                    await upStream.WriteAsync(head.AsMemory(0, 8), token).ConfigureAwait(false);
                    await upStream.FlushAsync(token).ConfigureAwait(false);
                    break;
                }

                var (access, label) = AdbProtocol.ClassifySyncVerb(verb);
                AdbAuthResult writeAuth = null;
                if (access == AccessClass.ForegroundWrite)
                {
                    writeAuth = await AuthorizeAsync(caller, deviceKey, access, label, clientStream, token).ConfigureAwait(false);
                    if (writeAuth == null) break;
                    if (!writeAuth.Allowed)
                    {
                        await WriteSyncFailAsync(clientStream, writeAuth.RejectReason, ct).ConfigureAwait(false);
                        break;
                    }
                }
                else if (readAuth == null)
                {
                    var ra = _mgr.AuthorizeAdb(caller, deviceKey, access, label);
                    if (!ra.Allowed)
                    {
                        await WriteSyncFailAsync(clientStream, ra.RejectReason, ct).ConfigureAwait(false);
                        break;
                    }
                    readAuth = ra;
                    readLabel = label;
                }

                try
                {
                    await upStream.WriteAsync(head.AsMemory(0, 8), token).ConfigureAwait(false);
                    if (!AdbProtocol.SyncVerbHasPath(verb))
                    {
                        // 不认识的动词：已按写入严格鉴权，剩余字节原样接力，不再猜协议结构
                        await upStream.FlushAsync(token).ConfigureAwait(false);
                        await RelayBidirectionalAsync(clientStream, upStream, token).ConfigureAwait(false);
                        break;
                    }
                    await CopyExactAsync(clientStream, upStream, arg, token).ConfigureAwait(false);
                    if (verb is "SEND" or "SND2")
                        await PumpSendBodyAsync(clientStream, upStream, token).ConfigureAwait(false);
                    await upStream.FlushAsync(token).ConfigureAwait(false);
                }
                finally
                {
                    if (writeAuth != null)
                        _mgr.EndAdbCall(deviceKey, AccessClass.ForegroundWrite, writeAuth.LeaseToken, label);
                }
            }
        }
        finally
        {
            if (readAuth != null)
                _mgr.EndAdbCall(deviceKey, AccessClass.ReadOnly, readAuth.LeaseToken, readLabel);
            // 给上游最后一个回包留出回传时间，再收掉回传泵
            try { await Task.WhenAny(down, Task.Delay(1000, CancellationToken.None)).ConfigureAwait(false); } catch { }
            linked.Cancel();
            try { await down.ConfigureAwait(false); } catch { }
        }
    }

    /// <summary>SEND 之后的文件体：DATA 帧带负载、DONE 帧只有 8 字节头，遇到别的帧交回命令层。</summary>
    static async Task PumpSendBodyAsync(NetworkStream clientStream, NetworkStream upStream, CancellationToken ct)
    {
        var head = new byte[8];
        while (true)
        {
            if (!await AdbProtocol.ReadExactAsync(clientStream, head, 0, 8, ct).ConfigureAwait(false)) return;
            string id = Encoding.ASCII.GetString(head, 0, 4);
            uint arg = BitConverter.ToUInt32(head, 4);
            await upStream.WriteAsync(head.AsMemory(0, 8), ct).ConfigureAwait(false);
            if (id != "DATA") return; // DONE 的 arg 是 mtime，没有负载
            await CopyExactAsync(clientStream, upStream, arg, ct).ConfigureAwait(false);
        }
    }

    static async Task CopyExactAsync(Stream from, Stream to, uint count, CancellationToken ct)
    {
        if (count == 0) return;
        if (count > MaxSyncFramePayload) throw new IOException($"sync 帧负载异常（{count} 字节）");
        var buf = System.Buffers.ArrayPool<byte>.Shared.Rent((int)Math.Min(count, 65536));
        try
        {
            long left = count;
            while (left > 0)
            {
                int want = (int)Math.Min(left, buf.Length);
                int n = await from.ReadAsync(buf.AsMemory(0, want), ct).ConfigureAwait(false);
                if (n <= 0) throw new IOException("sync 通道提前断开");
                await to.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                left -= n;
            }
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buf); }
    }

    const uint MaxSyncFramePayload = 16 * 1024 * 1024;

    static bool IsDeviceScopedHostCommand(string service) =>
        AdbTarget.TryParse(service, out var target) && target.Command != null;

    // ================= 认出命令要发给哪台 =================

    /// <summary>
    /// 命令指的是哪台受管模拟器。null = 真机或没有模拟器在跑，直通；
    /// <see cref="AdbAccess.UnknownTarget"/> = 有模拟器在跑但定不下来是哪台，读放行、写拒绝。
    /// </summary>
    async Task<(string Serial, string DeviceKey)> ResolveTargetAsync(AdbTarget target, string service, CancellationToken ct)
    {
        if (target is { Command: "disconnect", Kind: TargetKind.Local })
        {
            // 不写地址是把网络连着的全断开：看实际会断到哪几台模拟器
            var keys = new HashSet<string>();
            foreach (var (serial, _) in await ListDevicesAsync(ct).ConfigureAwait(false))
                if (await _mgr.KeyBySerial(serial).ConfigureAwait(false) is { } hit && _mgr.IsRunning(hit)) keys.Add(hit);   // 关了机还残留 offline 的不算
            return (service, keys.Count > 1 ? AdbAccess.UnknownTarget : keys.FirstOrDefault());
        }
        switch (target.Kind)
        {
            case TargetKind.Serial: return (target.Value, await _mgr.KeyBySerial(target.Value).ConfigureAwait(false));
            case TargetKind.Usb: return (service, null);
            case TargetKind.Any or TargetKind.Local:
                if (_mgr.SingleRunningDeviceKey() is { } only) return (service, only);
                break;
        }
        if (!_mgr.AnyRunning()) return (service, null);

        // 没写设备号、或只写了 -t 编号：问上游现在连着哪些
        var devices = await ListDevicesAsync(ct).ConfigureAwait(false);
        var match = target.Kind == TargetKind.Id
            ? devices.Where(d => d.Id == target.Value).ToList()
            : devices.Where(d => target.Kind == TargetKind.Any || d.Serial.Contains(':') || d.Serial.StartsWith("emulator-")).ToList();
        return match.Count == 1
            ? (match[0].Serial, await _mgr.KeyBySerial(match[0].Serial).ConfigureAwait(false))
            : (service, AdbAccess.UnknownTarget);
    }

    /// <summary>上游的设备清单（adb devices -l）。问不到就是空的。</summary>
    async Task<List<(string Serial, string Id)>> ListDevicesAsync(CancellationToken ct)
    {
        var found = new List<(string, string)>();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(2000);
        try
        {
            using var up = await ConnectUpstreamAsync(limit.Token).ConfigureAwait(false);
            var stream = up.GetStream();
            await AdbProtocol.WritePacketAsync(stream, "host:devices-l", limit.Token).ConfigureAwait(false);
            if (await AdbProtocol.ReadStatusAsync(stream, limit.Token).ConfigureAwait(false) != "OKAY") return found;
            string text = await AdbProtocol.ReadPacketAsync(stream, limit.Token).ConfigureAwait(false) ?? "";
            foreach (string line in text.Split('\n'))
            {
                var parts = line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2) continue;
                found.Add((parts[0], parts.FirstOrDefault(p => p.StartsWith("transport_id:"))?["transport_id:".Length..]));
            }
        }
        catch (Exception e) when (e is IOException or SocketException or InvalidDataException || e is OperationCanceledException && !ct.IsCancellationRequested) { }
        return found;
    }

    // ================= 发起命令的进程没了，收掉它的在途标记 =================

    internal int ClientCheckMs = 5000;
    /// <summary>测试替换：连进来的进程是谁。</summary>
    internal Func<int, ClientIdentity> IdentifyClient;

    /// <summary>
    /// 正常断开时转发自己会结束。上游或设备卡着不回时，光看连接等不到结果，
    /// 所以隔几秒看一眼发起的进程还在不在，不在了就断开这条，在途计数随之归还。
    /// </summary>
    async Task WatchClientAsync(ClientIdentity caller, CancellationTokenSource connection)
    {
        // 读不到创建时间的进程（Birth 是占位值）无从核对，只能靠连接自己断
        if (caller?.ClientStamp is not { Birth: > 1 } stamp) return;
        try
        {
            while (true)
            {
                await Task.Delay(ClientCheckMs, connection.Token).ConfigureAwait(false);
                if (ProcessStamp.IsAlive(stamp, _mgr.StampOf)) continue;
                connection.Cancel();
                return;
            }
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException) { }
    }

    /// <summary>
    /// 照常转发一次原始截图，顺便把帧头记下来（开头 4 字节是 OKAY，之后才是命令的输出）。
    /// 学到了，以后这台的原始截图也能走厂商接口；学不出来就一直这样转发。
    /// </summary>
    async Task RelayLearningAsync(string deviceKey, Stream client, Stream upstream, CancellationToken ct)
    {
        var head = new byte[16];
        int got = 0;
        long total = 0, skipped = 0;
        await RelayBidirectionalAsync(client, upstream, ct, chunk =>
        {
            var span = chunk.Span;
            if (skipped < 4)
            {
                int drop = (int)Math.Min(4 - skipped, span.Length);
                skipped += drop;
                span = span[drop..];
            }
            total += span.Length;
            if (got < head.Length && span.Length > 0)
            {
                int take = Math.Min(head.Length - got, span.Length);
                span[..take].CopyTo(head.AsSpan(got));
                got += take;
            }
        }).ConfigureAwait(false);
        Shots?.Learn(deviceKey, head, got, total);
    }

    static async Task RelayBidirectionalAsync(Stream client, Stream upstream, CancellationToken ct, Action<ReadOnlyMemory<byte>> watch)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var c2u = Task.Run(async () =>
        {
            try { await client.CopyToAsync(upstream, 65536, linked.Token).ConfigureAwait(false); }
            catch { }
            finally { try { if (upstream is NetworkStream ns) ns.Socket.Shutdown(SocketShutdown.Send); } catch { } }
        }, linked.Token);

        var u2c = Task.Run(async () =>
        {
            var buf = new byte[65536];
            try
            {
                int n;
                while ((n = await upstream.ReadAsync(buf, linked.Token).ConfigureAwait(false)) > 0)
                {
                    watch(buf.AsMemory(0, n));
                    await client.WriteAsync(buf.AsMemory(0, n), linked.Token).ConfigureAwait(false);
                }
            }
            catch { }
            finally { linked.Cancel(); }
        }, linked.Token);

        await Task.WhenAll(c2u, u2c).ConfigureAwait(false);
    }

    static async Task RelayBidirectionalAsync(Stream client, Stream upstream, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var c2u = Task.Run(async () =>
        {
            try { await client.CopyToAsync(upstream, 65536, linked.Token).ConfigureAwait(false); }
            catch { }
            finally { try { if (upstream is NetworkStream ns) ns.Socket.Shutdown(SocketShutdown.Send); } catch { } }
        }, linked.Token);

        var u2c = Task.Run(async () =>
        {
            try { await upstream.CopyToAsync(client, 65536, linked.Token).ConfigureAwait(false); }
            catch { }
            finally { linked.Cancel(); }
        }, linked.Token);

        await Task.WhenAll(c2u, u2c).ConfigureAwait(false);
    }

    // ================= 上游 adb 托管与端口反查 =================

    readonly object _upstreamLock = new();
    Task _ensuring = Task.CompletedTask;

    /// <summary>确保上游 adb 服务在跑。拉起它最长要 10 秒，同一时间只拉一次，别的连接等同一个结果，不拿锁等。</summary>
    Task EnsureUpstreamAsync()
    {
        lock (_upstreamLock)
            return _ensuring.IsCompleted ? _ensuring = Task.Run(EnsureUpstream) : _ensuring;
    }

    void EnsureUpstream()
    {
        if (!Isolation.MayUsePort(_cfg.UpstreamPort)) return;
        if (!IsPortBound(_cfg.UpstreamPort))
        {
            _reconnectPending = true;
            StartUpstreamServer();
            if (!IsPortBound(_cfg.UpstreamPort)) return;
        }
        if (!_reconnectPending || _disposed) return;
        _reconnectPending = false;
        _mgr.Reconnect = Reconnect;
        Reconnect.Trigger();
    }

    void LaunchAdbServer()
    {
        string adb = _cfg.PreferredAdbExe;
        if (string.IsNullOrEmpty(adb) || !File.Exists(adb))
        {
            Log.Line("[警告] 找不到任何 adb.exe，网关上游未启动");
            return;
        }
        try
        {
            Isolation.CheckProgram(adb);
            using var p = Process.Start(UpstreamStartInfo(adb));
            p?.WaitForExit(10000);
        }
        catch (Exception ex)
        {
            Log.Error("启动上游 adb 服务失败", ex);
        }
    }

    internal ProcessStartInfo UpstreamStartInfo(string adb)
    {
        var psi = new ProcessStartInfo(adb, $"-P {_cfg.UpstreamPort} start-server")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(adb),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.Environment["ADB_MDNS"] = "0";
        // 真的 adb 一起来会自己从 5555 往上扫本机模拟器。万一假目录里混进了真 adb，也不让它扫
        if (AppPaths.Current.Isolated) psi.Environment["ADB_LOCAL_TRANSPORT_MAX_PORT"] = "5553";
        AdbPortSetup.Scrub(psi);
        return psi;
    }

    async Task WatchUpstreamAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(5000, ct).ConfigureAwait(false);
                await EnsureUpstreamAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch { }
        }
    }

    static bool IsPortBound(int port)
    {
        try
        {
            using var c = new TcpClient();
            c.Connect(IPAddress.Loopback, port);
            return true;
        }
        catch { return false; }
    }

    static void TryKillServerOnPort(int port, IPAddress address = null)
    {
        if (!Isolation.MayUsePort(port))
        {
            Log.Line($"[警告] 隔离实例：端口 {port} 上是沙盒外面的服务，没有让它退出");
            return;
        }
        try
        {
            using var c = new TcpClient();
            c.Connect(address ?? IPAddress.Loopback, port);
            using var s = c.GetStream();
            byte[] pkt = Encoding.ASCII.GetBytes("0009host:kill");
            s.Write(pkt, 0, pkt.Length);
            s.Flush();
        }
        catch { }
    }

    static int LookupClientPid(int clientLocalPort, int gatewayPort)
    {
        int size = 64 * 1024;
        IntPtr buf = Marshal.AllocHGlobal(size);
        try
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                uint r = GetExtendedTcpTable(buf, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0);
                if (r == 122)
                {
                    Marshal.FreeHGlobal(buf);
                    buf = Marshal.AllocHGlobal(size * 2);
                    size *= 2;
                    continue;
                }
                if (r != 0) return 0;

                int n = Marshal.ReadInt32(buf);
                for (int i = 0; i < n; i++)
                {
                    IntPtr row = buf + 4 + i * 24;
                    int state = Marshal.ReadInt32(row);
                    int lport = SwapPort(Marshal.ReadInt32(row, 8));
                    int rport = SwapPort(Marshal.ReadInt32(row, 16));
                    int pid = Marshal.ReadInt32(row, 20);
                    if (state == MIB_TCP_STATE_ESTAB && lport == clientLocalPort && rport == gatewayPort && pid > 4)
                        return pid;
                }
                return 0;
            }
            return 0;
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    static int SwapPort(int raw) => ((raw & 0xFF) << 8) | ((raw >> 8) & 0xFF);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        try { Shots?.Dispose(); } catch { }
        try { _listener?.Stop(); } catch { }
        foreach (var e in _extra) { try { e.Listener.Stop(); } catch { } }
        if (_cfg.EnableGateway) TryKillServerOnPort(_cfg.UpstreamPort);
        _cts.Dispose();
    }
}
