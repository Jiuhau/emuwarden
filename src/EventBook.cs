namespace EmuWarden;

/// <summary>发生过什么：托盘「最近记录」的 30 条，和落盘的事件（<see cref="AuditLog"/>）。只记，不做判断。</summary>
sealed class EventBook(DeviceTable table)
{
    readonly List<GatewayEvent> _recentEvents = new();

    /// <summary>落盘的事件记录：拦截、占用、释放、强制操作、绕过迹象。</summary>
    internal readonly AuditLog Audit = new(Log.DataDir);
    static readonly TimeSpan BlockMerge = TimeSpan.FromMinutes(1), ChannelMerge = TimeSpan.FromMinutes(10);

    public List<GatewayEvent> RecentEvents
    {
        get { lock (table.Gate) return _recentEvents.ToList(); }
    }

    public void RecordEvent(string who, string device, string action, string decision)
    {
        lock (table.Gate)
        {
            _recentEvents.Insert(0, new GatewayEvent
            {
                At = table.Now(),
                Who = who ?? "?",
                Device = device ?? "-",
                Action = action ?? "-",
                Decision = decision,
            });
            if (_recentEvents.Count > 30) _recentEvents.RemoveAt(_recentEvents.Count - 1);
        }
    }

    /// <summary>拦下一条命令：托盘的最近记录和落盘的事件各记一笔。</summary>
    public void RecordBlock(string who, string device, string action, string why, string detail = null)
    {
        RecordEvent(who, device, action, "拦截：" + (detail ?? why));
        Audit.Add(AuditLog.Block, device, who, $"{action}：{why}", table.Now(), BlockMerge);
    }

    /// <summary>有人开了直通设备的通道（tcp、本地套接字、端口转发）。读内存这类后台用法要靠它，所以只记不拦、不占位。</summary>
    internal void NoteChannel(ClientIdentity caller, string deviceKey, string service)
    {
        if (caller == null || caller.IsInternal || string.IsNullOrEmpty(deviceKey) || AdbProtocol.ChannelOf(service) is not { } channel) return;
        Audit.Add(AuditLog.Channel, deviceKey, caller.For(deviceKey).FormatWho(), channel, table.Now(), ChannelMerge);
    }

    /// <summary>看到有命令没经过管家。只记录。</summary>
    internal void NoteBypass(string deviceKey, string who, string text) =>
        Audit.Add(AuditLog.Bypass, deviceKey ?? "-", who, text, table.Now(), ChannelMerge);

    /// <summary>鼠标或键盘监听被系统摘掉过，已经重新装上。中间那段你在画面里动手，管家不知道。</summary>
    internal void NoteHookRevived(string which, DateTime since)
    {
        string text = $"{which}监听被系统摘掉，已重新装上；{since:HH:mm:ss} 之后你在画面里的操作可能没算进去";
        Log.Line("[警告] " + text);
        Audit.Add(AuditLog.InputLost, "-", "模拟器管家", text, table.Now());
    }
}
