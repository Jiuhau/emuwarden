using static EmuWarden.Native;

namespace EmuWarden;

/// <summary>
/// 管家的门面：把各块接起来，对外（网关、控制管道、托盘、气泡、观测器）只露这一个类，自己不做判断。
/// 哪块管什么见各类开头的说明，调用只往一个方向走：
/// 网关鉴权 / 领用 / 空闲关机 → 开关机 → 占用规则 → 人在不在用 → 记录 → 设备状态。
/// </summary>
sealed class DeviceManager
{
    internal const int ReadToolMaxSeconds = Occupancy.ReadToolMaxSeconds;

    readonly DeviceTable _table = new();
    readonly DeviceCatalog _catalog;
    readonly EventBook _book;
    readonly HumanUse _human;
    readonly Occupancy _occupancy;
    readonly PowerWatch _watch;
    readonly PowerControl _power;
    readonly IdleClose _idle;
    readonly LeaseControl _leases;
    readonly AdbAccess _access;
    readonly StatusReport _report;
    readonly ClockGuard _clock;
    readonly StateStore _store;
    readonly MemoryWatch _memory;
    DateTime _lastIdleSweep = DateTime.MinValue;

    public DeviceManager(EmuConfig cfg, TargetResolver resolver)
    {
        _catalog = new(cfg, resolver);
        _book = new(_table);
        _human = new(_table, cfg, resolver, _book);
        _occupancy = new(_table, cfg, _book, _human);
        _watch = new(_table, _book);
        _power = new(_table, cfg, _catalog, _book, _human, _occupancy, _watch);
        _idle = new(_table, cfg, _catalog, _human, _occupancy, _power, _watch);
        _leases = new(_table, cfg, _catalog, _book, _human, _occupancy, _power);
        _access = new(_table, _catalog, _book, _human, _occupancy);
        _report = new(_table, cfg, _catalog, _book, _human, _occupancy, _watch);
        _clock = new(_table, cfg);
        _memory = new(_table, cfg, _human);
        _store = new(_table);
        _store.LoadState();
    }

    // ================= 测试替换 =================

    internal Func<DateTime> Now { set => _table.Now = value; }
    internal Func<string, IDisposable> LockDevice { set => _table.LockDevice = value; }
    internal Func<int, ProcessStamp> StampOf { get => _table.StampOf; set => _table.StampOf = value; }
    internal Func<List<TargetResolver.EmuWindow>> WindowsOverride { get => _catalog.WindowsOverride; set => _catalog.WindowsOverride = value; }
    internal Func<List<TargetResolver.EmuWindow>> ProcessesOverride { get => _catalog.ProcessesOverride; set => _catalog.ProcessesOverride = value; }
    /// <summary>跑 mumu-cli 查各台 MuMu 的地址。</summary>
    internal Func<(int code, string output)> MuMuQuery { set => _catalog.MuMu.Query = value; }
    internal Func<IntPtr, TargetResolver.EmuWindow> WindowOfOverride { set => _human.WindowOfOverride = value; }
    internal Func<IntPtr, bool> ExactForeground { get => _human.ExactForeground; set => _human.ExactForeground = value; }
    internal Func<IntPtr, IntPtr, POINT, bool> InScreenArea { get => _human.InScreenArea; set => _human.InScreenArea = value; }
    internal Func<string, TargetResolver.EmuWindow, bool, string> PowerStopHandler { set => _power.PowerStopHandler = value; }
    internal Func<string, bool, string> PowerStartHandler { set => _power.PowerStartHandler = value; }
    internal Func<string, string, Func<bool>, bool> NotifyPaneHandler
    {
        set
        {
            _leases.NotifyPaneHandler = value;
            _memory.NotifyPaneHandler = (p, m, n) => value(p, m, n) ? NoticeResult.Sent : NoticeResult.NotSent;
        }
    }
    /// <summary>雷电内存提醒，测试里直接扫一轮。</summary>
    internal MemoryWatch Memory => _memory;
    internal LdInventory Ld => _power.Ld;
    internal string StartWithRetry(string key, Func<int, BootResult> start) => _power.StartWithRetry(key, start);

    // ================= 网关 =================

    public AdbAuthResult AuthorizeAdb(ClientIdentity caller, string deviceKey, AccessClass access, string actionLabel,
        string service = null, string serial = null, bool askUser = true) =>
        _access.AuthorizeAdb(caller, deviceKey, access, actionLabel, service, serial, askUser);
    public void EndAdbCall(string deviceKey, AccessClass access, string tokenOrReaderKey, string actionLabel) =>
        _access.EndAdbCall(deviceKey, access, tokenOrReaderKey, actionLabel);
    internal string RefuseDisconnect(ClientIdentity caller, string deviceKey) => _access.RefuseDisconnect(caller, deviceKey);
    internal bool IsConsentPending(PendingConsent consent) => _human.IsConsentPending(consent);
    internal void LeaveConsent(PendingConsent consent, string why) => _human.LeaveConsent(consent, why);
    internal long ConsentWaitLimit() => _human.ConsentWaitLimit();
    public ExplicitLease[] FindExplicitLeasesForLineage(ProcessStamp[] lineage) => _occupancy.FindExplicitLeasesForLineage(lineage);
    internal Task<string> KeyBySerial(string serial) => _catalog.KeyBySerial(serial);
    public string ResolveDeviceKeyBySerial(string serial) => KeyBySerial(serial).GetAwaiter().GetResult();
    public string SingleRunningDeviceKey() => _catalog.Single();
    internal bool AnyRunning() => _catalog.AnyRunning();
    internal bool IsRunning(string deviceKey) => _catalog.Find(deviceKey) != null;
    /// <summary>这台现在是第几个实例、界面进程号。没开着返回 null。给厂商截图接口用。</summary>
    internal (int Index, int Pid)? FindInstance(string deviceKey) =>
        _catalog.Find(deviceKey) is { Index: >= 0, Pid: > 0 } w ? (w.Index, w.Pid) : null;
    internal string SerialOf(string deviceKey) => _catalog.SerialOf(deviceKey, null, latest: false);
    /// <summary>这台的一次截图是从厂商接口拿的，不是设备上的 screencap。只用来给读屏标明来源。</summary>
    internal void NoteVendorFrame(string deviceKey) => _table.NoteVendorFrame(deviceKey);
    internal UpstreamReconnect Reconnect { set => _watch.Reconnect = value; }
    internal List<string> RunningDeviceKeys() => _catalog.RunningKeys();

    /// <summary>网关启动时定下：额外监听的 adb 端口，和没经过管家的提示。只在状态里展示。</summary>
    internal int[] ExtraGatewayPorts { get => _report.ExtraGatewayPorts; set => _report.ExtraGatewayPorts = value; }
    internal Func<(bool Listening, string Error)> GatewayState { set => _report.GatewayState = value; }
    internal string[] AdbPortWarnings { get => _report.AdbPortWarnings; set => _report.AdbPortWarnings = value; }

    // ================= 控制管道 =================

    public object Acquire(string deviceKey, ClientIdentity caller, string label, string requestId, string priority, bool startIfOff, int waitSeconds) =>
        _leases.Acquire(deviceKey, caller, label, requestId, priority, startIfOff, waitSeconds);
    public object Heartbeat(string deviceKey, string leaseToken, ClientIdentity caller) => _leases.Heartbeat(deviceKey, leaseToken, caller);
    public object Release(string deviceKey, string leaseToken, ClientIdentity caller, bool close) => _leases.Release(deviceKey, leaseToken, caller, close);
    public void ForceRelease(string deviceKey, ClientIdentity caller = null) => _leases.ForceRelease(deviceKey, caller);
    public object ReadBegin(string deviceKey, ClientIdentity caller, string actionLabel = "读屏辅助") => _leases.ReadBegin(deviceKey, caller, actionLabel);
    public object ReadEnd(string deviceKey, string token) => _leases.ReadEnd(deviceKey, token);
    public object Power(string deviceKey, string action, ClientIdentity caller, bool force) => _power.Power(deviceKey, action, caller, force);
    public object Status(string deviceKey = null) => _report.Status(deviceKey);
    internal object HoldForUser(string deviceKey, ClientIdentity caller) => _human.HoldForUser(deviceKey, caller);

    // ================= 用户的输入、气泡和托盘 =================

    public void OnHumanInput(IntPtr hwnd, POINT pt, bool keyboard) => _human.OnHumanInput(hwnd, pt, keyboard);
    public void OnInjectedInput(IntPtr hwnd, POINT pt, bool keyboard) => _human.OnInjectedInput(hwnd, pt, keyboard);
    public void OnInjectedText(IntPtr hwnd) => _human.OnInjectedText(hwnd);
    public bool ToggleHumanHold(string deviceKey) => _human.ToggleHumanHold(deviceKey);
    public bool GrantHumanConsent(string deviceKey) => _human.GrantHumanConsent(deviceKey);
    public bool DenyHumanConsent(string deviceKey) => _human.DenyHumanConsent(deviceKey);
    public void CancelAutoClose(string deviceKey) => _idle.CancelAutoClose(deviceKey);
    public int CancelAllAutoClose() => _idle.CancelAllAutoClose();
    public List<DeviceSnapshot> SnapshotForUi() => _report.SnapshotForUi();
    public bool Paused { get => _table.Paused; set => _table.Paused = value; }

    public void ClearVisuals()
    {
        lock (_table.Gate)
        {
            foreach (var d in _table.Devices.Values)
            {
                d.Ring?.Dispose(); d.Ring = null;
                d.Label?.Dispose(); d.Label = null;
                foreach (var b in d.Buttons) b.Dispose();
                d.Buttons.Clear();
                d.RingKey = d.LabelKey = d.ButtonsKey = null;
            }
        }
    }

    // ================= 后台观测器 =================

    public ListenRow[] Listens { get => _catalog.Listens; set => _catalog.Listens = value; }
    public bool RemotePresent { get => _human.RemotePresent; set => _human.RemotePresent = value; }
    internal Action RemoteScanWanted { set => _human.RemoteScanWanted = value; }
    internal long RemoteScanBegin() => _human.RemoteScanBegin();
    internal void RemoteScanEnd(long mark, bool present) => _human.RemoteScanEnd(mark, present);
    public volatile (ClientIdentity Identity, string Action, string DeviceKey)[] ObservedTools = Array.Empty<(ClientIdentity, string, string)>();

    // ================= 记录 =================

    internal AuditLog Audit => _book.Audit;
    public List<GatewayEvent> RecentEvents => _book.RecentEvents;
    internal void NoteChannel(ClientIdentity caller, string deviceKey, string service) => _book.NoteChannel(caller, deviceKey, service);
    internal void NoteBypass(string deviceKey, string who, string text) => _book.NoteBypass(deviceKey, who, text);
    internal void NoteHookRevived(string which, DateTime since) => _book.NoteHookRevived(which, since);
    internal void NoteVendorPower(string kind, int index, string who) => _watch.NoteVendorPower(kind, index, who);

    // ================= 定时巡检 =================

    public void ResetTimers(string why) => _clock.ResetTimers(why);
    public void SaveState() => _store.SaveState();
    internal void SweepIdle() => _idle.SweepIdle();

    public void TickMaintenance()
    {
        var now = _table.Now();
        // 同步低频观察到的 Frida / scrcpy 工具作为只读活动
        var tools = ObservedTools;
        StateStore.SavedState saving = null;
        lock (_table.Gate)
        {
            _clock.DetectClockJumpLocked(now);

            foreach (var (id, act, devKey) in tools)
            {
                if (string.IsNullOrEmpty(devKey) || id == null) continue;
                var d = _table.GetOrCreate(devKey);
                d.LastAnyActivityAt = now;
                d.AutoCloseDeadline = null;
                string rk = "obs:" + id.ActorKey;
                d.Readers[rk] = new ReaderActivity { Token = rk, Identity = id, Action = act, LastActivityAt = now };
            }

            foreach (var d in _table.Devices.Values) _occupancy.SweepDeviceLocked(d, now);
            Audit.Tick(now);

            if (_table.Dirty && (now - _store.LastSave).TotalSeconds >= 3) saving = _store.CaptureLocked();
        }
        if (saving != null) _store.WriteState(saving);

        _memory.Tick(now);

        if ((now - _lastIdleSweep).TotalSeconds >= 5)
        {
            _lastIdleSweep = now;
            SweepIdle();
        }
    }
}
