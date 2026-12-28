using static EmuWarden.Native;

namespace EmuWarden;

/// <summary>ADB 访问分类：只读、前台写入、全局命令。</summary>
enum AccessClass
{
    ReadOnly,
    ForegroundWrite,
    HostGlobal,
}

sealed class ForegroundHolder
{
    public OperationTrace Trace { get; set; }
    public string Token { get; init; }
    public bool IsExplicit { get; set; }
    public bool IsUpdatePriority { get; set; }
    public ClientIdentity Identity { get; set; }
    public string Label { get; set; }
    public string RequestId { get; set; }
    public DateTime AcquiredAt { get; init; }
    public DateTime LastActivityAt { get; set; }
    public DateTime LastContactAt { get; set; }
    public string LastAction { get; set; }
    public int InFlight { get; set; }
    public bool Closing { get; set; }
}

sealed class ReaderActivity
{
    public OperationTrace Trace { get; set; }
    public ClientIdentity Identity { get; init; }
    public string Action { get; set; }
    public DateTime LastActivityAt { get; set; }
    public int InFlight { get; set; }
    public string Token { get; init; }
    /// <summary>这次读屏开始时，这台已经从厂商接口取过几帧。结束时一减就知道这次的画面是哪来的。</summary>
    public long VendorFramesAtStart { get; init; }
}

sealed class PendingPreemption
{
    public ClientIdentity Requester { get; init; }
    public string Label { get; init; }
    public DateTime RequestedAt { get; init; }
    public DateTime Deadline { get; init; }
    public bool Notified { get; set; }
}

/// <summary>人工操作期间 AI 想用前台时弹给用户的「AI 申请使用」：用户点同意就立刻交给这个 AI，点拒绝或不理会就继续等。</summary>
sealed class PendingConsent
{
    public string DeviceKey { get; init; }
    public ClientIdentity Requester { get; init; }
    public string Action { get; init; }
    public DateTime RequestedAt { get; set; }
    public DateTime Deadline { get; set; }
    /// <summary>正挂着等结果的命令数；最后一条走了，申请一起撤掉。</summary>
    public int Waiters { get; set; }
}

sealed class DeviceState
{
    public string DeviceKey { get; init; }
    public string DisplayName { get; set; }
    public IntPtr Hwnd { get; set; }
    public IntPtr AboveOnlyHwnd { get; set; }
    public ProcessStamp InstanceStamp { get; set; }

    public ForegroundHolder Foreground { get; set; }
    public PendingPreemption Preemption { get; set; }
    public Dictionary<string, ReaderActivity> Readers { get; } = new();

    public bool HumanHold { get; set; }
    public DateTime? HumanLastInputAt { get; set; }
    /// <summary>最近一次桌面工具点画面或按键（没有远程软件在场时的模拟输入），只用来提示。</summary>
    public DateTime? DesktopToolAt { get; set; }
    public DateTime? DesktopToolLoggedAt { get; set; }
    public PendingConsent Consent { get; set; }
    public DateTime? ConsentMuteUntil { get; set; }
    public DateTime LastAnyActivityAt { get; set; }
    /// <summary>虚拟机进程内存超线时给调用方看的一句话；没超线是 null。见 <see cref="MemoryWatch"/>。</summary>
    public string MemoryHint { get; set; }
    /// <summary>这台一共有几次截图是从厂商接口拿的（见 <see cref="VendorScreencap"/>）。只用来标明读屏画面的来源。</summary>
    public long VendorFrames;
    public DateTime? AutoCloseDeadline { get; set; }
    /// <summary>上次巡检时关机是停着的（维护任务占着设备锁、门禁暂停、自动关机没开）。恢复后先走倒计时，不直接关。</summary>
    public bool CloseSuspended { get; set; }
    public ProcessStamp AutoCloseCancelledInstance { get; set; }
    public bool Closing { get; set; }
    public bool HiddenByUser { get; set; }

    // 渲染层缓存
    public LayeredWindow Ring { get; set; }
    public LayeredWindow Label { get; set; }
    /// <summary>加按钮时整个换新列表：输入钩子等别的线程会同时遍历它。</summary>
    public List<LayeredWindow> Buttons { get; set; } = new();
    public List<Size> ButtonSizes { get; set; }
    public RECT? LastBounds { get; set; }
    public string RingKey { get; set; }
    public string LabelKey { get; set; }
    public Size LabelSize { get; set; }
    public string ButtonsKey { get; set; }
    public string LastLogKey { get; set; }
}

sealed class GatewayEvent
{
    public DateTime At { get; init; }
    public string Who { get; init; }
    public string Device { get; init; }
    public string Action { get; init; }
    public string Decision { get; init; }
}

/// <summary>不经管家发生的开关机（厂商命令行、模拟器界面等）。只记录，不拦、不杀进程。</summary>
/// <param name="Who">看到是谁跑的厂商命令行；没看到为空。</param>
sealed record ExternalPower(DateTime At, string Device, string Action, bool DuringMaintenance, string Who = null);

sealed class DeviceSnapshot
{
    public DeviceState State { get; init; }
    public TargetResolver.EmuWindow Window { get; init; }
    public int HumanPauseSeconds { get; init; }
    public int ConsentSeconds { get; init; }
    public List<ReaderActivity> LiveReaders { get; init; } = new();
    public bool DesktopTool { get; init; }
}
