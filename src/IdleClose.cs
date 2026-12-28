namespace EmuWarden;

/// <summary>巡检：看哪些开着、哪些闲够 5 分钟，倒计时，到点关机。</summary>
sealed class IdleClose(DeviceTable table, EmuConfig cfg, DeviceCatalog catalog, HumanUse human, Occupancy occupancy, PowerControl power, PowerWatch watch)
{
    internal void SweepIdle()
    {
        var now = table.Now();
        var running = catalog.Running();
        foreach (var (key, w) in running)
            if (key.StartsWith("mumu:")) catalog.MuMu.Prepare(key, w.Pid);

        var toClose = new List<(string Key, TargetResolver.EmuWindow Win, ProcessStamp Inst)>();

        lock (table.Gate)
        {
            watch.ObservePowerLocked(running, now);

            foreach (var (key, w) in running)
            {
                var d = table.GetOrCreate(key);
                d.DisplayName = w.Name;
                if (w.Hwnd != IntPtr.Zero) d.Hwnd = w.Hwnd;
                var inst = table.StampOf(w.Pid);
                if (inst == null) continue;
                if (d.InstanceStamp != inst)
                {
                    d.InstanceStamp = inst;
                    d.LastAnyActivityAt = now;
                    d.AutoCloseDeadline = null;
                }

                if (table.Paused || !cfg.AutoClose) d.CloseSuspended = true;
                if (table.Paused || !cfg.AutoClose || d.Closing || table.AutoClosing.Contains(key))
                {
                    d.AutoCloseDeadline = null;
                    continue;
                }
                if (d.HumanHold || human.HumanPauseWaitLocked(d, now) > 0 || d.Foreground != null ||
                    Occupancy.HasActiveReadersLocked(d, now) || d.AutoCloseCancelledInstance == inst)
                {
                    d.AutoCloseDeadline = null;
                    continue;
                }

                // 用户正远程连着：可能只看不点，一律按活跃处理，断开后重新从头计时。
                if (human.RemotePresent)
                {
                    d.LastAnyActivityAt = now;
                    d.AutoCloseDeadline = null;
                    continue;
                }

                // 外部设备范围锁存在说明仍有定时计划任务在操作
                var rangeGuard = key.StartsWith("test:") ? null : table.LockDevice(key);
                if (rangeGuard == null && !key.StartsWith("test:"))
                {
                    d.AutoCloseDeadline = null;
                    d.CloseSuspended = true;
                    continue;
                }
                rangeGuard?.Dispose();
                if (d.CloseSuspended)
                {
                    d.CloseSuspended = false;
                    occupancy.LeaveCountdownLocked(d, now);
                }

                var idleDeadline = d.LastAnyActivityAt.AddSeconds(cfg.IdleCloseSeconds);
                if (d.AutoCloseDeadline == null && now >= idleDeadline.AddSeconds(-cfg.CountdownShowSeconds))
                {
                    d.AutoCloseDeadline = idleDeadline;
                    Log.Line($"空闲 {key}：已持续空闲，进入关机倒计时（{(int)Math.Max(0, (idleDeadline - now).TotalSeconds)} 秒后关闭）");
                }
                if (d.AutoCloseDeadline != null && now >= d.AutoCloseDeadline.Value)
                {
                    d.Closing = true;
                    d.AutoCloseDeadline = null;
                    table.AutoClosing.Add(key);
                    toClose.Add((key, w, inst));
                }
            }

            // 清理已关机的纯空闲状态
            foreach (var d in table.Devices.Values.ToList())
            {
                if (!running.ContainsKey(d.DeviceKey) && d.Foreground == null && !d.Closing)
                {
                    d.Hwnd = IntPtr.Zero;
                    d.AutoCloseDeadline = null;
                    d.HumanHold = false;
                }
            }
        }

        foreach (var item in toClose)
        {
            Task.Run(() =>
            {
                string err;
                try
                {
                    err = table.StampOf(item.Win.Pid) == item.Inst
                        ? power.StopOwned(item.Key, item.Win, false, "自动关机")
                        : "模拟器进程已变化";
                }
                catch (Exception ex) { err = ex.Message; }
                lock (table.Gate)
                {
                    table.AutoClosing.Remove(item.Key);
                    if (table.Devices.TryGetValue(item.Key, out var d))
                    {
                        d.Closing = false;
                        if (err == null)
                        {
                            occupancy.ResetDeviceOnStoppedLocked(d);
                            Log.Line($"空闲 {item.Key}：已自动关闭模拟器并核实退出");
                        }
                        else
                        {
                            d.LastAnyActivityAt = table.Now();
                            Log.Line($"空闲 {item.Key}：自动关机失败（{err}）");
                        }
                    }
                }
            });
        }
    }

    public void CancelAutoClose(string deviceKey)
    {
        var w = catalog.Find(deviceKey);
        lock (table.Gate)
        {
            if (!table.Devices.TryGetValue(deviceKey, out var d)) return;
            if (w != null) d.AutoCloseCancelledInstance = table.StampOf(w.Pid);
            d.AutoCloseDeadline = null;
            d.LastAnyActivityAt = table.Now();
            Log.Line($"气泡 {deviceKey}：用户取消了本次自动关机");
        }
    }

    public int CancelAllAutoClose()
    {
        int count = 0;
        var running = catalog.Running();
        lock (table.Gate)
        {
            foreach (var d in table.Devices.Values)
            {
                if (d.AutoCloseDeadline != null)
                {
                    if (running.TryGetValue(d.DeviceKey, out var w)) d.AutoCloseCancelledInstance = table.StampOf(w.Pid);
                    d.AutoCloseDeadline = null;
                    d.LastAnyActivityAt = table.Now();
                    count++;
                }
            }
        }
        return count;
    }
}
