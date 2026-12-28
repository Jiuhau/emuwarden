namespace EmuWarden;

static class Reply
{
    /// <summary>控制管道上「没办成」的统一格式。</summary>
    public static object Fail(string state, string reason) => new { ok = false, state, reason };
}

/// <summary>
/// 各台设备现在的状态，和保护它们的那把锁。别的块都在它上面干活，它不调用任何别的块。
/// 名字以 Locked 结尾的方法要先拿着 Gate 再调。拿着 Gate 时只读写内存和本机小文件，
/// 不能跑外部命令、等别的线程或扫进程：网关、界面和控制管道都等着它。
/// </summary>
sealed class DeviceTable
{
    public readonly object Gate = new();
    public readonly Dictionary<string, DeviceState> Devices = new();
    /// <summary>空闲到点、正在自动关的。</summary>
    public readonly HashSet<string> AutoClosing = new();
    /// <summary>正在等它开机：这期间调用方在等结果，发不了心跳。</summary>
    public readonly HashSet<string> Booting = new();
    /// <summary>占用或持续接管变过，还没存盘。</summary>
    public bool Dirty;
    /// <summary>用户在托盘上暂停了门禁。</summary>
    public bool Paused;
    readonly Dictionary<string, IDisposable> _rangeLocks = new();

    internal Func<DateTime> Now = () => DateTime.Now;
    internal Func<int, ProcessStamp> StampOf = ProcessStamp.Of;
    /// <summary>和定时更新脚本共用的设备锁；拿不到返回 null。</summary>
    internal Func<string, IDisposable> LockDevice = DeviceRangeLock.TryAcquire;

    public DeviceState GetOrCreate(string key)
    {
        if (!Devices.TryGetValue(key, out var d))
        {
            Devices[key] = d = new DeviceState { DeviceKey = key, DisplayName = key, LastAnyActivityAt = Now() };
        }
        return d;
    }

    /// <summary>这台又有一次截图是从厂商接口拿的。只是个计数，读屏结束时拿来标明来源。</summary>
    public void NoteVendorFrame(string key)
    {
        lock (Gate)
            if (Devices.TryGetValue(key ?? "", out var d)) d.VendorFrames++;
    }

    public bool TryHoldRangeLocked(string key)
    {
        if (key.StartsWith("test:") || _rangeLocks.ContainsKey(key)) return true;
        var g = LockDevice(key);
        if (g == null) return false;
        _rangeLocks[key] = g;
        return true;
    }

    public void DropRangeLocked(string key)
    {
        if (_rangeLocks.Remove(key, out var g)) g.Dispose();
    }

    public bool MaintenanceHeldLocked(string key)
    {
        if (key.StartsWith("test:") || _rangeLocks.ContainsKey(key)) return false;
        try
        {
            using var guard = LockDevice(key);
            return guard == null;
        }
        catch (Exception ex) { Log.Error("核对维护锁失败", ex); return false; }
    }
}
