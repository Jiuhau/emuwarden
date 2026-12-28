namespace EmuWarden;

/// <summary>系统对时或睡眠醒来，墙上时钟一次跳过去时，把各种计时重新起算。</summary>
sealed class ClockGuard(DeviceTable table, EmuConfig cfg)
{
    long _lastTickMono = Environment.TickCount64;
    DateTime _lastTickWall = DateTime.MinValue;

    /// <summary>
    /// 所有超时（空闲关机、租约心跳、人工暂停）都按墙上时钟算，系统对时或从睡眠醒来之后，
    /// 时间会一次性跳过去，醒来瞬间就能判成「已空闲 5 分钟」直接关机。
    /// 这里比对墙上时钟和单调时钟的差值识别跳变，跳了就把各种计时重新起算。
    /// 唤醒事件由托盘另行直接调用 ResetTimers。
    /// </summary>
    public void DetectClockJumpLocked(DateTime now)
    {
        long mono = Environment.TickCount64;
        if (_lastTickWall == DateTime.MinValue)
        {
            _lastTickWall = now;
            _lastTickMono = mono;
            return;
        }
        double wallMs = (now - _lastTickWall).TotalMilliseconds;
        double monoMs = mono - _lastTickMono;
        _lastTickWall = now;
        _lastTickMono = mono;
        if (Math.Abs(wallMs - monoMs) < 5000) return;
        Log.Line($"检测到时间跳变约 {(wallMs - monoMs) / 1000:0} 秒（系统对时或休眠唤醒），空闲计时与租约心跳重新起算");
        ResetTimersLocked(now);
    }

    void ResetTimersLocked(DateTime now)
    {
        foreach (var d in table.Devices.Values)
        {
            d.LastAnyActivityAt = now;
            d.AutoCloseDeadline = null;
            if (d.HumanLastInputAt != null) d.HumanLastInputAt = now;
            if (d.Consent != null)
            {
                // 原地改时间：挂着的命令认的是这个对象
                d.Consent.RequestedAt = now;
                d.Consent.Deadline = now.AddSeconds(cfg.ConsentPromptSeconds);
            }
            if (d.ConsentMuteUntil != null) d.ConsentMuteUntil = now;
            if (d.Foreground != null)
            {
                d.Foreground.LastActivityAt = now;
                d.Foreground.LastContactAt = now;
            }
            if (d.Preemption != null)
            {
                d.Preemption = new PendingPreemption
                {
                    Requester = d.Preemption.Requester,
                    Label = d.Preemption.Label,
                    RequestedAt = now,
                    Deadline = now.AddSeconds(cfg.PreemptionWaitSeconds),
                    Notified = d.Preemption.Notified,
                };
            }
            foreach (var r in d.Readers.Values) r.LastActivityAt = now;
        }
        table.Dirty = true;
    }

    /// <summary>系统从睡眠唤醒、或系统时间被改之后调用：各种计时重新起算，别让醒来第一拍就关机。</summary>
    public void ResetTimers(string why)
    {
        var now = table.Now();
        lock (table.Gate)
        {
            _lastTickWall = now;
            _lastTickMono = Environment.TickCount64;
            ResetTimersLocked(now);
        }
        Log.Line($"{why}：空闲计时与租约心跳重新起算");
    }
}
