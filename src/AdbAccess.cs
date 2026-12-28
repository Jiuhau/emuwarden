namespace EmuWarden;

/// <summary>Waiting 非空：被人工暂停挡住，但用户正在看本调用方的申请，调用方应挂着等结果。</summary>
sealed record AdbAuthResult(bool Allowed, string RejectReason, string LeaseToken, AccessClass Access,
    PendingConsent Waiting = null);

/// <summary>网关每转发一条命令前来问能不能执行：只读放行，写入在空闲时顺手占位，有人在用就拦下并说明是谁。</summary>
sealed class AdbAccess(DeviceTable table, DeviceCatalog catalog, EventBook book, HumanUse human, Occupancy occupancy)
{
    /// <summary>有模拟器在跑，但认不出这条命令要发给哪台。</summary>
    internal const string UnknownTarget = "?";

    /// <summary>
    /// 网关在转发每条受管模拟器命令前调用。
    /// 只读：永远放行、不抢前台、刷新 Readers 与防关机计时；
    /// 写入：混合无感门禁——空闲自动占位，已被他人占着或人工暂停/接管则明确拦截并说明持有者。
    /// askUser=false 是等完用户之后的那次重新鉴权，不再弹新申请。
    /// </summary>
    public AdbAuthResult AuthorizeAdb(ClientIdentity caller, string deviceKey, AccessClass access, string actionLabel,
        string service = null, string serial = null, bool askUser = true)
    {
        if (deviceKey == UnknownTarget && access == AccessClass.ForegroundWrite && caller is { IsInternal: false } && !table.Paused)
        {
            book.RecordBlock(caller.FormatWho(), UnknownTarget, actionLabel, "没写清是哪台");
            string how = service?.StartsWith("host:disconnect", StringComparison.OrdinalIgnoreCase) == true ? "adb disconnect <设备号>" : "adb -s <设备号> …";
            return new(false, $"有模拟器在运行，但看不出这条命令要发给哪一台，没有执行。请写明设备号重试：{how}" +
                "（设备号看 adb devices，或 emuwarden 的 status）", null, access);
        }
        if (caller == null || caller.IsInternal || string.IsNullOrEmpty(deviceKey) || !DeviceCatalog.IsKey(deviceKey))
            return new(true, null, null, access);

        if (access == AccessClass.HostGlobal)
            return new(true, null, null, access);

        caller = caller.For(deviceKey);
        var now = table.Now();
        string who = caller.FormatWho();
        var trace = new OperationTrace(now, deviceKey, "adb", service: service, serial: serial,
            caller: caller, action: actionLabel);
        AdbAuthResult granted;

        lock (table.Gate)
        {
            var d = table.GetOrCreate(deviceKey);
            occupancy.SweepDeviceLocked(d, now);
            d.LastAnyActivityAt = now;
            d.AutoCloseDeadline = null;
            d.HiddenByUser = false;

            // 1. 只读通道：永远并行放行（即使人工在操作或别的 AI 占着前台）
            if (access == AccessClass.ReadOnly)
            {
                // read_begin 的内部截屏也会经过 ADB。沿用这次读屏的调用，不拿截屏命令覆盖它。
                if (caller.Lineage.Length > 0)
                {
                    var reads = d.Readers.Values.Where(x => x.InFlight > 0 && x.Trace?.IsReadTool == true &&
                        x.Identity?.ClientStamp != null && caller.Lineage.Contains(x.Identity.ClientStamp))
                        .Select(x => x.Trace).Distinct().Take(2).ToArray();
                    if (reads.Length == 1) trace = reads[0];
                }
                string rkey = caller.ActorKey ?? ("reader:" + (caller.OwnerStamp?.Pid ?? 0));
                if (!d.Readers.TryGetValue(rkey, out var r))
                {
                    d.Readers[rkey] = new ReaderActivity
                    {
                        Trace = trace,
                        Token = Guid.NewGuid().ToString("N"),
                        Identity = caller,
                        Action = actionLabel,
                        LastActivityAt = now,
                        InFlight = 1,
                    };
                }
                else
                {
                    r.Action = actionLabel;
                    r.Trace = trace;
                    r.LastActivityAt = now;
                    r.InFlight++;
                }
                // 如果持有者自己也在做只读，顺带刷新其活跃时间
                if (d.Foreground != null && Occupancy.SameActor(d.Foreground.Identity, caller))
                {
                    d.Foreground.Trace = trace;
                    d.Foreground.LastActivityAt = now;
                    d.Foreground.LastContactAt = now;
                }
                book.RecordEvent(who, deviceKey, actionLabel, "只读放行");
                return new(true, null, rkey, AccessClass.ReadOnly);
            }

            // 2. 前台写入通道
            if (table.Paused)
            {
                book.RecordEvent(who, deviceKey, actionLabel, "观察已暂停，放行");
                return new(true, null, null, AccessClass.ForegroundWrite);
            }

            if (d.Closing || table.AutoClosing.Contains(deviceKey))
            {
                string msg = $"模拟器 {deviceKey} 正在关机中，请稍候";
                book.RecordBlock(who, deviceKey, actionLabel, "正在关机");
                return new(false, msg, null, AccessClass.ForegroundWrite);
            }

            // 2a. 人工持续接管优先于一切普通 AI（除非高优更新？不，用户点「持续接管」时游戏更新先提示/拦）
            if (d.HumanHold)
            {
                string msg = $"你已开启「持续接管」{deviceKey}，请先在模拟器上方气泡点击「还给 AI」后再操作";
                book.RecordBlock(who, deviceKey, actionLabel, "你在持续接管", "持续接管中");
                return new(false, msg, null, AccessClass.ForegroundWrite);
            }

            // 2b. 画面内人工临时暂停 30 秒
            int hWait = human.HumanPauseWaitLocked(d, now);
            if (hWait > 0 && !caller.IsUpdatePriority)
            {
                var (ask, waiting) = askUser ? human.AskHumanConsentLocked(d, caller, actionLabel, now) : ("", null);
                string msg = $"用户在模拟器画面内刚操作过，AI 前台暂停中（剩余 {hWait} 秒后自动恢复）{ask}";
                book.RecordBlock(who, deviceKey, actionLabel, "你刚在画面里操作过", $"人工暂停 {hWait}s");
                return new(false, msg, null, AccessClass.ForegroundWrite, waiting);
            }

            // 2c. 检查当前是否正被高优更新等待让行（非更新任务一律拦截）
            if (d.Preemption != null && !Occupancy.SameActor(d.Preemption.Requester, caller))
            {
                int left = Math.Max(1, (int)Math.Ceiling((d.Preemption.Deadline - now).TotalSeconds));
                string msg = $"游戏更新（{d.Preemption.Label}）正在等待接管 {deviceKey}（{left} 秒后强抢），请暂停写入并释放";
                book.RecordBlock(who, deviceKey, actionLabel, "游戏更新让行中");
                return new(false, msg, null, AccessClass.ForegroundWrite);
            }

            // 2d. 已有前台持有者：核对是不是同一个人
            if (d.Foreground != null)
            {
                if (Occupancy.SameActor(d.Foreground.Identity, caller))
                {
                    d.Foreground.Trace = trace;
                    d.Foreground.LastActivityAt = now;
                    d.Foreground.LastContactAt = now;
                    d.Foreground.LastAction = actionLabel;
                    d.Foreground.InFlight++;
                    table.Dirty = true;
                    book.RecordEvent(who, deviceKey, actionLabel, "持有者放行");
                    return new(true, null, d.Foreground.Token, AccessClass.ForegroundWrite);
                }

                // 不是同一个人：高优更新如果被显式标记，可直接接管（因为 acquire 已做过温和抢占）
                string holderWho = d.Foreground.Identity?.FormatWho() ?? d.Foreground.Label ?? "其他任务";
                int idleMins = Math.Max(0, (int)Math.Floor((now - d.Foreground.LastActivityAt).TotalMinutes));
                string idleDesc = idleMins < 1 ? "刚刚还在操作" : $"已空闲 {idleMins} 分钟";
                string msg = $"模拟器 {deviceKey} 当前由 {holderWho} 占用（{idleDesc}，最近：{d.Foreground.LastAction ?? "使用中"}）。请先联系该窗口确认让出，或等其释放后再试";
                book.RecordBlock(who, deviceKey, actionLabel, $"{holderWho} 占用中");
                return new(false, msg, null, AccessClass.ForegroundWrite);
            }

            // 2e. 设备空闲：玩法 2 —— 无感自动帮当前窗口记上前台占用并放行！
            if (!table.TryHoldRangeLocked(deviceKey))
            {
                string msg = $"模拟器 {deviceKey} 正被外部维护锁占用，请稍后再试";
                book.RecordBlock(who, deviceKey, actionLabel, "维护任务占着设备锁", "外部范围锁忙");
                return new(false, msg, null, AccessClass.ForegroundWrite);
            }

            var holder = new ForegroundHolder
            {
                Trace = trace,
                Token = Guid.NewGuid().ToString("N"),
                IsExplicit = caller.ExplicitLeaseToken != null,
                IsUpdatePriority = caller.IsUpdatePriority,
                Identity = caller,
                Label = who,
                AcquiredAt = now,
                LastActivityAt = now,
                LastContactAt = now,
                LastAction = actionLabel,
                InFlight = 1,
            };
            d.Foreground = holder;
            table.Dirty = true;
            Log.Line($"网关 {deviceKey}：{who} 自动占位（{actionLabel}）");
            book.RecordEvent(who, deviceKey, actionLabel, "空闲自动占位并放行");
            book.Audit.Add(AuditLog.Hold, deviceKey, who, $"自动占位（{actionLabel}）", now);
            granted = new(true, null, holder.Token, AccessClass.ForegroundWrite);
            if (d.InstanceStamp != null) return granted;
        }
        // 巡检还没见过这台：记下是哪次开机，免得巡检第一次见到时把闲置时间清零。要扫进程，在锁外做
        var inst = catalog.Find(deviceKey) is { } w ? table.StampOf(w.Pid) : null;
        lock (table.Gate)
            if (table.Devices.TryGetValue(deviceKey, out var d)) d.InstanceStamp ??= inst;
        return granted;
    }

    /// <summary>
    /// 断开一台的 adb 连接（adb disconnect）。只有别的窗口占着时才拦：它不动设备里的东西，掉线重连前常要先断一下，
    /// 所以不看维护锁（多半就是调用方自己拿着的），也不顺手占位。放行返回 null。
    /// </summary>
    public string RefuseDisconnect(ClientIdentity caller, string deviceKey)
    {
        if (caller == null || caller.IsInternal || !DeviceCatalog.IsKey(deviceKey)) return null;
        const string action = "断开设备";
        caller = caller.For(deviceKey);
        string who = caller.FormatWho();
        lock (table.Gate)
        {
            var d = table.GetOrCreate(deviceKey);
            var now = table.Now();
            occupancy.SweepDeviceLocked(d, now);
            if (table.Paused || d.Foreground == null || Occupancy.SameActor(d.Foreground.Identity, caller))
            {
                Occupancy.TouchHolderLocked(d, caller, now);
                book.RecordEvent(who, deviceKey, action, "放行");
                return null;
            }
            string holder = d.Foreground.Identity?.FormatWho() ?? d.Foreground.Label ?? "其他任务";
            book.RecordBlock(who, deviceKey, action, $"{holder} 占用中");
            return $"模拟器 {deviceKey} 当前由 {holder} 占用，不能断开它的 adb 连接。请先联系该窗口确认让出，或等其释放后再试";
        }
    }

    public void EndAdbCall(string deviceKey, AccessClass access, string tokenOrReaderKey, string actionLabel)
    {
        if (string.IsNullOrEmpty(deviceKey) || string.IsNullOrEmpty(tokenOrReaderKey)) return;
        var now = table.Now();
        lock (table.Gate)
        {
            if (!table.Devices.TryGetValue(deviceKey, out var d)) return;
            d.LastAnyActivityAt = now;
            if (access == AccessClass.ReadOnly)
            {
                if (d.Readers.TryGetValue(tokenOrReaderKey, out var r))
                {
                    r.InFlight = Math.Max(0, r.InFlight - 1);
                    r.LastActivityAt = now;
                    if (!string.IsNullOrEmpty(actionLabel)) r.Action = actionLabel;
                    Occupancy.TouchHolderLocked(d, r.Identity, now);   // 持有者自己的长时间只读，结束时才开始算闲
                }
            }
            else if (d.Foreground != null && d.Foreground.Token == tokenOrReaderKey)
            {
                d.Foreground.InFlight = Math.Max(0, d.Foreground.InFlight - 1);
                d.Foreground.LastActivityAt = now;
                d.Foreground.LastContactAt = now;
                if (!string.IsNullOrEmpty(actionLabel)) d.Foreground.LastAction = actionLabel;
            }
        }
    }
}
