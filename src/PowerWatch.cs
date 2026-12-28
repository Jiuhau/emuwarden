namespace EmuWarden;

/// <summary>开着的模拟器有没有被管家以外的谁开了、关了，或自己崩溃。只看只记，不拦。</summary>
sealed class PowerWatch(DeviceTable table, EventBook book)
{
    internal volatile UpstreamReconnect Reconnect;
    Dictionary<string, TargetResolver.EmuWindow> _seen;   // 上一轮巡检看到在运行的设备，null = 还没有基线
    readonly Dictionary<string, int> _missing = new();
    public readonly Dictionary<string, DateTime> OwnStarts = new(), OwnStops = new();   // 管家自己发起、等着巡检认领
    readonly Dictionary<string, ExitWatch> _exits = new();  // 开着的模拟器主进程，没了以后问退出码
    public readonly List<ExternalPower> ExternalPower = new();
    readonly List<(string Kind, int Index, string Who, DateTime At)> _vendorPower = new();

    public void ObservePowerLocked(Dictionary<string, TargetResolver.EmuWindow> running, DateTime now)
    {
        var current = running.Where(kv => DeviceCatalog.IsKey(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
        void Track(string key, int pid)
        {
            if (_exits.TryGetValue(key, out var old) && old.Pid == pid) return;
            old?.Dispose();
            if (ExitWatch.Open(pid, parentToo: true) is { } watch) _exits[key] = watch; else _exits.Remove(key);
        }

        if (_seen == null)   // 管家刚启动：已经开着的不算新开机
        {
            _seen = current;
            foreach (var (key, w) in current) Track(key, w.Pid);
            return;
        }

        bool Claim(Dictionary<string, DateTime> marks, string key) => marks.Remove(key, out var until) && now <= until;

        foreach (var (key, w) in current)
        {
            _missing.Remove(key);
            if (!_seen.TryGetValue(key, out var old))
            {
                OwnStops.Remove(key);
                if (!Claim(OwnStarts, key)) RecordExternalPowerLocked(key, "start", now);
            }
            // 两轮之间关了又开：同一类主进程换了号，旧进程已经不在
            else if (old.Pid != w.Pid && string.Equals(old.Proc, w.Proc, StringComparison.OrdinalIgnoreCase) && table.StampOf(old.Pid) == null)
            {
                bool ours = Claim(OwnStarts, key);
                ours |= Claim(OwnStops, key);
                if (!ours) RecordExternalPowerLocked(key, "restart", now, _exits.GetValueOrDefault(key)?.ExitCode);
            }
            _seen[key] = w;
            Track(key, w.Pid);
        }

        foreach (var key in _seen.Keys.Where(k => !current.ContainsKey(k)).ToList())
        {
            // 连续两轮都不见才算关机，进程扫描偶尔漏一次不记
            int misses = _missing.GetValueOrDefault(key) + 1;
            if (misses < 2) { _missing[key] = misses; continue; }
            _missing.Remove(key);
            _seen.Remove(key);
            _exits.Remove(key, out var watch);
            Reconnect?.Cancel(key);
            if (!Claim(OwnStops, key)) RecordExternalPowerLocked(key, "stop", now, watch?.ExitCode);
            watch?.Dispose();
        }
    }

    /// <param name="exitCode">原来那个主进程的退出码，问不出为空。</param>
    void RecordExternalPowerLocked(string key, string action, DateTime now, uint? exitCode = null)
    {
        if (action is "start" or "restart") Reconnect?.Trigger(key);
        bool maintenance = table.MaintenanceHeldLocked(key);
        string who = TakeVendorPowerLocked(key, now);
        bool crashed = ExitWatch.IsCrash(exitCode);
        if (crashed) who = $"模拟器程序自己崩溃（{exitCode:x8}）";
        ExternalPower.Insert(0, new ExternalPower(now, key, action, maintenance, who));
        if (ExternalPower.Count > 30) ExternalPower.RemoveAt(ExternalPower.Count - 1);
        string what = action == "start" ? "开机" : action == "stop" ? "关机" : "重启";
        string note = (maintenance ? "（当时有维护任务持锁）" : "") + (exitCode != null && !crashed ? $"（退出码 {(int)exitCode}）" : "");
        Log.Line(crashed ? $"开关机 {key}：{who}，不是谁关的{(action == "restart" ? "，之后又被打开" : "")}{note}，只记录"
            : $"开关机 {key}：发现非管家发起的{what}{note}{(who != null ? "，" + who : "")}，只记录");
        book.Audit.Add(AuditLog.ExternalPower, key, who ?? "没看到是谁", what + note, now);
    }

    /// <summary>看到有人跑厂商命令行开关机。过几秒巡检确认真的开了或关了，再连同是谁一起记。</summary>
    /// <param name="index">第几台；-1 = 全部或没写清。</param>
    internal void NoteVendorPower(string kind, int index, string who)
    {
        lock (table.Gate) _vendorPower.Add((kind, index, who, table.Now()));
    }

    string TakeVendorPowerLocked(string key, DateTime now)
    {
        _vendorPower.RemoveAll(v => (now - v.At).TotalSeconds > 120);
        return _vendorPower.LastOrDefault(v => key == $"{v.Kind}:{v.Index}" || v.Index < 0 && key.StartsWith(v.Kind + ":")).Who;
    }

    public static object Describe(ExternalPower e) =>
        e == null ? null : new { at = e.At, device = e.Device, action = e.Action, during_maintenance = e.DuringMaintenance, who = e.Who };
}
