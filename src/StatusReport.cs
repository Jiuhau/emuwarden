namespace EmuWarden;

/// <summary>把现在的情况整理成给人和 AI 看的：控制管道的 status，和气泡、托盘用的快照。</summary>
sealed class StatusReport(DeviceTable table, EmuConfig cfg, DeviceCatalog catalog, EventBook book, HumanUse human, Occupancy occupancy, PowerWatch watch)
{
    // 只读状态接口版本：只增字段不加版本，改名、删字段或改含义才加
    internal const int StatusApiVersion = 1;
    /// <summary>网关启动时定下：额外监听的 adb 端口，和没经过管家的提示。只在状态里展示。</summary>
    internal int[] ExtraGatewayPorts = Array.Empty<int>();
    internal string[] AdbPortWarnings = Array.Empty<string>();
    /// <summary>网关这会儿接没接上端口，没接上是为什么。</summary>
    internal Func<(bool Listening, string Error)> GatewayState = () => (false, null);

    public object Status(string deviceKey = null)
    {
        var now = table.Now();
        var running = catalog.Running();
        var keys = running.Keys.ToHashSet();
        lock (table.Gate)
        {
            foreach (var d in table.Devices.Values)
            {
                occupancy.SweepDeviceLocked(d, now);
                if (d.Foreground != null || d.HumanHold || Occupancy.HasActiveReadersLocked(d, now))
                    keys.Add(d.DeviceKey);
            }
        }
        if (deviceKey != null)
        {
            if (!DeviceCatalog.IsKey(deviceKey)) return Reply.Fail("invalid", "设备编号格式无效");
            keys = new HashSet<string> { deviceKey };
        }

        var list = new List<object>();
        foreach (var k in keys.OrderBy(x => x))
        {
            var cur = running.GetValueOrDefault(k);
            string serial = catalog.SerialOf(k, cur, latest: false);
            lock (table.Gate)
            {
                var d = table.Devices.GetValueOrDefault(k);
                int hWait = d != null ? human.HumanPauseWaitLocked(d, now) : 0;
                var readers = d?.Readers.Values.Where(r => Occupancy.IsReaderLiveLocked(r, now)).Select(r => new
                {
                    who = r.Identity?.FormatWho() ?? "只读任务",
                    action = r.Action,
                    in_flight = r.InFlight > 0,
                }).ToArray() ?? Array.Empty<object>();
                int? autoCloseIn = d?.AutoCloseDeadline is DateTime dl ? Math.Max(0, (int)Math.Ceiling((dl - now).TotalSeconds)) : null;
                string state = d?.Closing == true ? "closing"
                    : d?.HumanHold == true ? "human_hold"
                    : hWait > 0 ? "human_paused"
                    : d?.Foreground != null ? "held"
                    : "available";
                list.Add(new
                {
                    device = k,
                    name = cur?.Name ?? d?.DisplayName ?? k,
                    running = cur != null,
                    visible = cur != null && cur.Hwnd != IntPtr.Zero,
                    hwnd = cur?.Hwnd.ToInt64() ?? 0,
                    pid = cur?.Pid ?? 0,
                    serial,
                    state,
                    human_hold = d?.HumanHold ?? false,
                    human_pause_seconds = hWait,
                    consent_pending = d?.Consent != null,
                    consent_from = d?.Consent?.Requester?.FormatWho(),
                    owner = d?.Foreground?.Identity?.FormatWho() ?? d?.Foreground?.Label,
                    owner_pane = d?.Foreground?.Identity?.Pane,
                    owner_action = d?.Foreground?.LastAction,
                    owner_idle_seconds = d?.Foreground != null ? Math.Max(0, (int)(now - d.Foreground.LastActivityAt).TotalSeconds) : (int?)null,
                    window = HerdrNames.Get(d?.Foreground?.Identity?.Pane),
                    label = d?.Foreground?.IsExplicit == true ? d.Foreground.Label : null,
                    acquired_at = d?.Foreground?.AcquiredAt,
                    last_action_at = d?.Foreground?.LastActivityAt,
                    last_contact = d?.Foreground?.LastContactAt,
                    global_paused = table.Paused,
                    external_power = PowerWatch.Describe(watch.ExternalPower.FirstOrDefault(e => e.Device == k)),
                    update_preempting = d?.Preemption != null,
                    memory_hint = d?.MemoryHint,
                    readers_count = readers.Length,
                    readers,
                    auto_close_in = autoCloseIn,
                });
            }
        }
        object[] external;
        lock (table.Gate) external = watch.ExternalPower.Where(e => deviceKey == null || e.Device == deviceKey).Select(PowerWatch.Describe).ToArray();
        return new
        {
            ok = true,
            state = "status",
            api_version = StatusApiVersion,
            version = AppPaths.Version,
            global_paused = table.Paused,
            external_power = external,
            setup_hint = AppPaths.Current.MissingEmulatorHint,
            gateway_port = cfg.EnableGateway ? cfg.GatewayPort : 0,
            upstream_port = cfg.EnableGateway ? cfg.UpstreamPort : 0,
            gateway_pid = Environment.ProcessId,
            gateway_listening = GatewayState().Listening,
            gateway_error = GatewayState().Error,
            extra_gateway_ports = ExtraGatewayPorts,
            adb_port_warnings = AdbPortWarnings,
            remote_present = human.RemotePresent,
            recent_events = book.Audit.Recent(20, deviceKey).Select(e => new
            {
                at = e.At, kind = e.Kind, kind_label = AuditLog.KindName(e.Kind), device = e.Device, who = e.Who, text = e.Text, repeat = e.Repeat,
            }).ToArray(),
            devices = list,
        };
    }

    public List<DeviceSnapshot> SnapshotForUi()
    {
        var now = table.Now();
        var wins = catalog.Windows(fresh: false);
        var list = new List<DeviceSnapshot>();
        lock (table.Gate)
        {
            foreach (var w in wins)
            {
                string key = TargetResolver.KeyOf(w);
                if (!DeviceCatalog.IsKey(key) && !key.StartsWith("test:")) continue;
                var d = table.GetOrCreate(key);
                d.DisplayName = w.Name;
                d.Hwnd = w.Hwnd;
                occupancy.SweepDeviceLocked(d, now);
                list.Add(new DeviceSnapshot
                {
                    State = d,
                    Window = w,
                    HumanPauseSeconds = human.HumanPauseWaitLocked(d, now),
                    ConsentSeconds = human.ConsentWaitLocked(d, now),
                    LiveReaders = d.Readers.Values.Where(r => Occupancy.IsReaderLiveLocked(r, now)).ToList(),
                    DesktopTool = d.DesktopToolAt is DateTime t && (now - t).TotalSeconds < HumanUse.DesktopToolShowSeconds,
                });
            }
        }
        return list;
    }
}
