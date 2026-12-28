namespace EmuWarden;

/// <summary>由管家发起的开机、关机、重启：先看能不能关，再交给厂商命令行，并让 <see cref="PowerWatch"/> 知道这次是自己人。</summary>
sealed class PowerControl(DeviceTable table, EmuConfig cfg, DeviceCatalog catalog, EventBook book, HumanUse human, Occupancy occupancy, PowerWatch watch)
{
    /// <summary>关一台（编号，窗口，强制），成了返回 null；测试替换。</summary>
    internal Func<string, TargetResolver.EmuWindow, bool, string> PowerStopHandler;
    internal readonly LdInventory Ld = new(cfg);
    /// <summary>测试替换：开一台并等就绪，成了返回 null。</summary>
    internal Func<string, bool, string> PowerStartHandler;

    public object Power(string deviceKey, string action, ClientIdentity caller, bool force)
    {
        if (!DeviceCatalog.IsKey(deviceKey))
            return Reply.Fail("invalid", "需要有效设备编号（ld:N 或 mumu:N）");
        if (action is not ("start" or "stop" or "restart"))
            return Reply.Fail("invalid", "action 必须是 start、stop 或 restart");
        caller = caller?.For(deviceKey);
        string who = $"{action} {(caller == null ? "托盘" : $"PID {caller.ClientStamp?.Pid}")}";

        if (action == "start")
        {
            var running = catalog.Find(deviceKey);
            if (running != null)
                return new { ok = true, state = "already_running", device = deviceKey, pid = running.Pid, hwnd = running.Hwnd.ToInt64(), serial = catalog.SerialOf(deviceKey, running, latest: true), memory_hint = MemoryHint(deviceKey) };
            string err = StartOwned(deviceKey, caller?.IsUpdatePriority ?? false, who);
            if (err != null)
            {
                var booting = catalog.Find(deviceKey);
                if (booting == null)
                {
                    Log.Line($"电源 {deviceKey}：启动失败——{err}");
                    return Reply.Fail("start_failed", err);
                }
                // 进程在跑只是系统没就绪：别报成启动失败，也别让它接着被当空闲关掉
                lock (table.Gate)
                {
                    var ds = table.GetOrCreate(deviceKey);
                    ds.LastAnyActivityAt = table.Now();
                    ds.AutoCloseDeadline = null;
                    ds.Hwnd = booting.Hwnd;
                    ds.DisplayName = booting.Name;
                    ds.InstanceStamp = table.StampOf(booting.Pid);
                    table.Dirty = true;
                }
                Log.Line($"电源 {deviceKey}：{caller?.FormatWho() ?? "外部"} 启动了模拟器，系统还没就绪——{err}");
                return new
                {
                    ok = false,
                    state = "starting",
                    device = deviceKey,
                    pid = booting.Pid,
                    serial = catalog.SerialOf(deviceKey, booting, latest: true),
                    retry_after = 15,
                    reason = $"模拟器已在启动，系统还没就绪（{err}），稍后重试",
                };
            }
            var w = catalog.Find(deviceKey);
            lock (table.Gate)
            {
                var d = table.GetOrCreate(deviceKey);
                d.LastAnyActivityAt = table.Now();
                d.AutoCloseDeadline = null;
                if (w != null) { d.Hwnd = w.Hwnd; d.DisplayName = w.Name; d.InstanceStamp = table.StampOf(w.Pid); }
            }
            Log.Line($"电源 {deviceKey}：{caller?.FormatWho() ?? "外部"} 启动了模拟器");
            return new { ok = true, state = "started", device = deviceKey, pid = w?.Pid ?? 0, hwnd = w?.Hwnd.ToInt64() ?? 0, serial = catalog.SerialOf(deviceKey, w, latest: true), memory_hint = MemoryHint(deviceKey) };
        }

        (string Holder, bool Hold) Using()
        {
            lock (table.Gate) return table.GetOrCreate(deviceKey) is var d ? (d.Foreground?.Token, d.HumanHold) : default;
        }
        var before = Using();
        var win = catalog.Find(deviceKey);
        if (win == null)
        {
            lock (table.Gate)
            {
                var d = table.GetOrCreate(deviceKey);
                var now = table.Now();
                occupancy.SweepDeviceLocked(d, now);
                // 没开着也可能有人占着：多半是领用后正在开机，进程还没出来
                if (caller != null && d.Foreground != null && !Occupancy.SameActor(d.Foreground.Identity, caller))
                {
                    if (!force) return Reply.Fail("busy", $"设备当前由 {d.Foreground.Identity?.FormatWho()} 占用（可能正在开机），不能关机或重启");
                    book.Audit.Add(AuditLog.Force, deviceKey, caller.FormatWho(), $"强制{(action == "stop" ? "关机" : "重启")}（没开着）；当时：{occupancy.UsersLocked(d, now)}", now);
                }
                // 查的这一会儿刚被别人领走或用户接管，说明正要用，不能当成关着的清掉
                if (before == (d.Foreground?.Token ?? before.Holder, d.HumanHold)) occupancy.ResetDeviceOnStoppedLocked(d);
            }
            return action == "stop"
                ? new { ok = true, state = "already_offline", device = deviceKey }
                : Power(deviceKey, "start", caller, force);
        }
        lock (table.Gate)
        {
            var d = table.GetOrCreate(deviceKey);
            var now = table.Now();
            occupancy.SweepDeviceLocked(d, now);
            string what = action == "stop" ? "关机" : "重启";
            // 用户本人在托盘上点的（没有调用方）说了算；从控制管道和命令行来的，用户在用时强制也不行
            bool byUser = caller == null;
            if (!byUser && human.UserBusyLocked(d, now) is { } busy)
            {
                if (force) book.RecordBlock(caller.FormatWho(), deviceKey, "强制" + what, busy.Why);
                return Reply.Fail("busy", $"{busy.Reason}，不能关机或重启{(force ? "，强制也不行" : "")}。{busy.Then}");
            }
            if (!byUser && !force)
            {
                if (Occupancy.HasActiveReadersLocked(d, now)) return Reply.Fail("busy", "仍有后台只读或逆向任务在跑，不能关机或重启");
                if (d.Foreground != null && !Occupancy.SameActor(d.Foreground.Identity, caller))
                    return Reply.Fail("busy", $"设备当前由 {d.Foreground.Identity?.FormatWho()} 占用，不能关机或重启");
            }
            // 留底：强行关的写清当时谁在用；用户自己关掉别人正用着的、维护任务占着设备锁也照关的，同样记下
            string by = caller?.FormatWho() ?? "你（托盘）";
            bool maintenance = table.MaintenanceHeldLocked(deviceKey);
            if (force || maintenance || byUser && (d.Foreground != null || Occupancy.HasActiveReadersLocked(d, now)))
                book.Audit.Add(AuditLog.Force, deviceKey, by, $"{(force ? "强制" : "")}{what}；当时：{occupancy.UsersLocked(d, now, maintenance)}", now);
            d.Closing = true;
            occupancy.DropForegroundLocked(d, $"被 {by} {(force ? "强制" : "")}{what}");
            d.Preemption = null;
        }

        string stopErr = StopOwned(deviceKey, win, force, who);
        lock (table.Gate)
        {
            if (table.Devices.TryGetValue(deviceKey, out var d))
            {
                d.Closing = false;
                if (stopErr == null) occupancy.ResetDeviceOnStoppedLocked(d);
            }
        }
        if (stopErr != null) return Reply.Fail("stop_failed", stopErr);
        Log.Line($"电源 {deviceKey}：{caller?.FormatWho() ?? "外部"} 关闭了模拟器");
        if (action == "stop")
            return new { ok = true, state = "stopped", device = deviceKey };

        return Power(deviceKey, "start", caller, force);
    }

    /// <summary>这台内存超线了的话给调用方的一句提示；没超是 null。见 <see cref="MemoryWatch"/>。</summary>
    string MemoryHint(string key)
    {
        lock (table.Gate) return table.Devices.GetValueOrDefault(key)?.MemoryHint;
    }

    public string StartOwned(string key, bool update, string who)
    {
        lock (table.Gate)
        {
            watch.OwnStarts[key] = table.Now().AddSeconds(cfg.BootReadySeconds + 60);
            table.Booting.Add(key);
        }
        string err;
        try
        {
            err = PowerStartHandler != null ? PowerStartHandler(key, update)
                : StartWithRetry(key, seconds => EmulatorCommands.Start(cfg, key, seconds, () => catalog.Find(key)?.Pid, Ld, who));
        }
        finally
        {
            lock (table.Gate)
            {
                table.Booting.Remove(key);
                if (table.Devices.TryGetValue(key, out var d) && d.Foreground != null) d.Foreground.LastContactAt = table.Now();
            }
        }
        if (err == null && cfg.AutoReversePorts.Length > 0) watch.Reconnect?.Trigger(key);
        // 进程起来了只是没就绪时保留认领；压根没起来就撤掉，免得随后的直开被算成自己的
        if (err != null && catalog.Find(key) == null)
            lock (table.Gate) watch.OwnStarts.Remove(key);
        return err;
    }

    /// <summary>雷电偶尔一启动就自己崩溃，再开一次通常就好。被人关掉的、没就绪的不重开。</summary>
    /// <param name="start">开机并等就绪，参数是最多等几秒。</param>
    internal string StartWithRetry(string key, Func<int, BootResult> start)
    {
        var began = DateTime.Now;
        var r = start(cfg.BootReadySeconds);
        if (!r.Crashed) return r.Error;
        Log.Line($"电源 {key}：{r.Error}，再开一次");
        lock (table.Gate) watch.OwnStarts[key] = table.Now().AddSeconds(cfg.BootReadySeconds + 60);   // 上次的认领可能已被巡检用掉
        // 两次合起来不超过原来的时限，调用方的等待时间是按它定的
        r = start(Math.Max(30, cfg.BootReadySeconds - (int)(DateTime.Now - began).TotalSeconds));
        return r.Crashed ? r.Error + "，重开一次还是这样" : r.Error;
    }

    public string StopOwned(string key, TargetResolver.EmuWindow w, bool force, string who)
    {
        lock (table.Gate) watch.OwnStops[key] = table.Now().AddSeconds(90);
        string err;
        try
        {
            err = PowerStopHandler != null ? PowerStopHandler(key, w, force)
                : EmulatorCommands.Close(cfg, key, w, force, ld: Ld, who: who);
        }
        catch { lock (table.Gate) watch.OwnStops.Remove(key); throw; }
        if (err == null) watch.Reconnect?.Cancel(key);
        else lock (table.Gate) watch.OwnStops.Remove(key);
        return err;
    }
}
