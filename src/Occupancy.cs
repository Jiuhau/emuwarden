namespace EmuWarden;

/// <summary>
/// 占用的规则：谁和谁算同一个占用者，什么时候算过期，放开时要做哪些事，这台现在有谁在用。
/// 占上由 <see cref="AdbAccess"/> 和 <see cref="LeaseControl"/> 做，放开只有这里一个出口。
/// </summary>
sealed class Occupancy(DeviceTable table, EmuConfig cfg, EventBook book, HumanUse human)
{
    /// <summary>读屏工具最长也用不了这么久；到了还没说结束，就是它没机会说了。</summary>
    internal const int ReadToolMaxSeconds = 240;

    public static bool SameActor(ClientIdentity a, ClientIdentity b)
    {
        if (a == null || b == null) return false;
        if (a.ExplicitLeaseToken != null && b.ExplicitLeaseToken != null)
            return b.Holds(a.ExplicitLeaseToken);   // b 一律是调用方，可能同时领着几台
        if (!string.IsNullOrEmpty(a.Pane) && !string.IsNullOrEmpty(b.Pane) &&
            ClientIdentity.IsAiKind(a.Kind) && ClientIdentity.IsAiKind(b.Kind))
            return a.Pane == b.Pane && a.Kind == b.Kind;
        if (a.AiClientStamp != null && b.AiClientStamp != null)
            return a.AiClientStamp == b.AiClientStamp;
        return a.ActorKey == b.ActorKey && a.OwnerStamp == b.OwnerStamp;
    }

    public static bool IsReaderLiveLocked(ReaderActivity r, DateTime now) =>
        r.InFlight > 0 || (now - r.LastActivityAt).TotalSeconds <= 6;

    public static bool HasActiveReadersLocked(DeviceState d, DateTime now) =>
        d.Readers.Values.Any(r => IsReaderLiveLocked(r, now));

    public ExplicitLease[] FindExplicitLeasesForLineage(ProcessStamp[] lineage)
    {
        if (lineage == null || lineage.Length == 0) return Array.Empty<ExplicitLease>();
        lock (table.Gate)
        {
            return table.Devices.Values
                .Where(d => d.Foreground is { IsExplicit: true } fg && fg.Identity?.OwnerStamp != null &&
                    lineage.Contains(fg.Identity.OwnerStamp))
                .Select(d => new ExplicitLease(d.DeviceKey, d.Foreground.Token, d.Foreground.Identity.ExplicitLeaseToken,
                    d.Foreground.Label ?? d.Foreground.Identity.DisplayName, d.Foreground.IsUpdatePriority,
                    d.Foreground.Identity.OwnerStamp))
                .ToArray();
        }
    }

    /// <summary>这台现在被谁用着，给强制操作留底。</summary>
    public string UsersLocked(DeviceState d, DateTime now, bool maintenance = false)
    {
        var users = new List<string>();
        if (d.Foreground != null) users.Add($"{d.Foreground.Identity?.FormatWho() ?? d.Foreground.Label} 占用中（{d.Foreground.LastAction ?? "使用中"}）");
        if (d.HumanHold) users.Add("你在持续接管");
        if (human.HumanPauseWaitLocked(d, now) > 0) users.Add("你刚在画面里操作过");
        users.AddRange(d.Readers.Values.Where(r => IsReaderLiveLocked(r, now)).Select(r => $"{r.Identity?.FormatWho() ?? "只读任务"} 在{r.Action}").Distinct());
        if (maintenance) users.Add("维护任务占着设备锁");
        return users.Count == 0 ? "没人在用" : string.Join("、", users);
    }

    public static void TouchHolderLocked(DeviceState d, ClientIdentity who, DateTime now)
    {
        if (d.Foreground == null || !SameActor(d.Foreground.Identity, who)) return;
        d.Foreground.LastActivityAt = now;
        d.Foreground.LastContactAt = now;
    }

    /// <summary>
    /// 有人占着、维护任务在做时不关机，放开时可能早已闲过自动关机的时限。不管谁放开、为什么放开，都先走完倒计时再关，
    /// 气泡上的「取消关机」要来得及点。
    /// </summary>
    public void LeaveCountdownLocked(DeviceState d, DateTime now)
    {
        var countdown = now.AddSeconds(cfg.CountdownShowSeconds - cfg.IdleCloseSeconds);
        if (d.LastAnyActivityAt < countdown) d.LastAnyActivityAt = countdown;
    }

    /// <summary>放掉前台占用的唯一出口：清掉持有者和设备锁，记下是谁的、为什么放。</summary>
    public void DropForegroundLocked(DeviceState d, string why)
    {
        if (d.Foreground is { } fg)
        {
            var now = table.Now();
            book.Audit.Add(AuditLog.Release, d.DeviceKey, fg.Identity?.FormatWho() ?? fg.Label, why, now);
            LeaveCountdownLocked(d, now);
        }
        d.Foreground = null;
        table.DropRangeLocked(d.DeviceKey);
        table.Dirty = true;
    }

    public void SweepDeviceLocked(DeviceState d, DateTime now)
    {
        // 抢占登记会挡住原持有者的新写入：发起方自己退出了、或过了强抢点还迟迟没人来接，
        // 就必须清掉，否则这台设备会被一条没人认领的抢占永久卡住。
        if (d.Preemption != null)
        {
            bool requesterAlive = ProcessStamp.IsAlive(d.Preemption.Requester?.OwnerStamp, table.StampOf);
            if (!requesterAlive || now > d.Preemption.Deadline.AddSeconds(60))
            {
                Log.Line($"清理 {d.DeviceKey} 的高优抢占登记（{(requesterAlive ? "过了强抢点无人接手" : "发起方已退出")}）");
                d.Preemption = null;
                table.Dirty = true;
            }
        }

        if (d.Foreground != null)
        {
            var fg = d.Foreground;
            bool ownerAlive = ProcessStamp.IsAlive(fg.Identity?.OwnerStamp, table.StampOf);
            bool aiAlive = fg.Identity?.AiClientStamp == null || ProcessStamp.IsAlive(fg.Identity.AiClientStamp, table.StampOf);
            bool claudeSameSession = true;
            if (fg.Identity?.Kind == ActorKind.Claude && fg.Identity.AiClientStamp != null)
            {
                var info = ClaudeSessions.Get(fg.Identity.AiClientStamp.Pid);
                if (!info.Alive) claudeSameSession = false;
            }
            bool explicitTimedOut = fg.IsExplicit && !table.Booting.Contains(d.DeviceKey) && (now - fg.LastContactAt).TotalSeconds > 45;
            // 无感占位是顺手记的，没人会来还：持有者一段时间没有任何命令、也没有命令还在跑，就放掉
            bool idledOut = !fg.IsExplicit && cfg.ImplicitHoldIdleSeconds > 0 &&
                (now - fg.LastActivityAt).TotalSeconds >= cfg.ImplicitHoldIdleSeconds &&
                !d.Readers.Values.Any(r => r.InFlight > 0 && SameActor(fg.Identity, r.Identity));
            if ((!ownerAlive || !aiAlive || !claudeSameSession || explicitTimedOut || idledOut) && fg.InFlight == 0)
            {
                string why = !ownerAlive || !aiAlive ? "窗口或进程已退出" : !claudeSameSession ? "Claude 会话已结束"
                    : explicitTimedOut ? "显式租约心跳超时" : $"{cfg.ImplicitHoldIdleSeconds / 60:0.#} 分钟没有命令，自动放开";
                Log.Line($"回收 {d.DeviceKey}：释放 {fg.Identity?.FormatWho()}（{why}）");
                DropForegroundLocked(d, why);
                d.Preemption = null;
            }
        }
        if (d.Consent != null) human.ConsentWaitLocked(d, now);   // 没人理的申请到点自己收掉

        foreach (var (rk, r) in d.Readers.ToList())
        {
            // 读屏的开始和结束是两次调用：中间工具被杀、或结束那次没送到，标记就没人来收
            if (r.InFlight > 0 && rk.StartsWith("mcp:") &&
                (r.Identity?.ClientStamp is { } reader && !ProcessStamp.IsAlive(reader, table.StampOf) ||
                 (now - r.LastActivityAt).TotalSeconds > ReadToolMaxSeconds))
            {
                Log.Line($"回收 {d.DeviceKey}：{r.Identity?.FormatWho()} 的读屏没有正常结束，标记收掉");
                d.Readers.Remove(rk);
                continue;
            }
            if (r.InFlight == 0 && (now - r.LastActivityAt).TotalSeconds > 15)
                d.Readers.Remove(rk);
        }
    }

    public void ResetDeviceOnStoppedLocked(DeviceState d)
    {
        d.Hwnd = IntPtr.Zero;
        d.InstanceStamp = null;
        DropForegroundLocked(d, "模拟器已关机");
        d.Preemption = null;
        d.Readers.Clear();
        d.HumanHold = false;
        d.HumanLastInputAt = null;
        d.DesktopToolAt = d.DesktopToolLoggedAt = null;
        human.ForgetInjectedLocked(d.DeviceKey);
        human.ClearConsentLocked(d, null);
        d.AutoCloseDeadline = null;
    }
}
