using System.Text.RegularExpressions;

namespace EmuWarden;

/// <summary>控制管道上的领用、心跳、释放和读屏登记，包括游戏更新请对方让出、到点强行接手。</summary>
sealed class LeaseControl(DeviceTable table, EmuConfig cfg, DeviceCatalog catalog, EventBook book, HumanUse human, Occupancy occupancy, PowerControl power)
{
    /// <summary>(面板, 正文, 还要不要送) → 送到没有。在后台线程上调用。</summary>
    internal Func<string, string, Func<bool>, bool> NotifyPaneHandler = HerdrNotice.Send;
    static readonly Regex RequestIdRegex = new(@"^[a-zA-Z0-9][a-zA-Z0-9._:-]{0,119}\z");

    public object Acquire(string deviceKey, ClientIdentity caller, string label, string requestId, string priority, bool startIfOff, int waitSeconds)
    {
        if (!DeviceCatalog.IsKey(deviceKey))
            return Reply.Fail("invalid", "需要有效设备编号（ld:N 或 mumu:N）");
        if (string.IsNullOrWhiteSpace(label) || label.Length > 120 || label.Any(char.IsControl))
            return Reply.Fail("invalid", "需要 1-120 字的任务名称");
        if (string.IsNullOrEmpty(requestId)) requestId = Guid.NewGuid().ToString("N");
        if (!RequestIdRegex.IsMatch(requestId))
            return Reply.Fail("invalid", "请求编号格式无效");

        bool isUpdate = string.Equals(priority, "update", StringComparison.OrdinalIgnoreCase);
        caller = caller.For(deviceKey);
        var trace = new OperationTrace(table.Now(), deviceKey, "acquire", label, caller: caller,
            action: isUpdate ? "游戏更新接管" : "领用设备");
        caller = new ClientIdentity
        {
            Kind = isUpdate ? ActorKind.Script : caller.Kind,
            ActorKey = caller.ActorKey,
            DisplayName = label,
            Pane = caller.Pane,
            Place = caller.Place,
            ViaScript = caller.ViaScript,
            ClientStamp = caller.ClientStamp,
            OwnerStamp = caller.OwnerStamp,
            AiClientStamp = caller.AiClientStamp,
            IsUpdatePriority = isUpdate,
            Lineage = caller.Lineage,
            ChainText = caller.ChainText,
        };

        var deadline = table.Now().AddSeconds(Math.Clamp(waitSeconds, 0, 90));
        string notifyPane = null;
        string notifyMsg = null;

        // 通知必须在任何一条 return 之前真正发出去：默认 wait_seconds=0 时，
        // 下面的循环会在第一圈就带着「已通知原窗口让行」返回，旧代码却把发送放在循环末尾，
        // 原窗口从头到尾收不到让行通知，30 秒后被直接强抢。
        void FlushNotify()
        {
            if (notifyPane == null) return;
            var p = notifyPane;
            var m = notifyMsg;
            notifyPane = null;
            notifyMsg = null;
            Task.Run(() =>
            {
                bool Waiting(DeviceState d) => d.Preemption?.Requester.OwnerStamp == caller.OwnerStamp && table.Now() < d.Preemption.Deadline;
                bool sent = NotifyPaneHandler(p, m, () => { lock (table.Gate) return Waiting(table.GetOrCreate(deviceKey)); });
                lock (table.Gate)
                    if (sent && table.GetOrCreate(deviceKey) is var d && Waiting(d)) d.Preemption.Notified = true;
            });
        }

        PendingConsent consent = null;   // 本次领用在等用户回应的申请
        string token = null;             // 领到的凭证
        bool startNow = false;
        while (true)
        {
            if (consent != null && !human.AwaitConsent(consent, caller))
                return Reply.Fail("busy", "调用方进程已退出，接管申请已撤掉");
            var now = table.Now();
            bool needSleep = false;
            lock (table.Gate)
            {
                var d = table.GetOrCreate(deviceKey);
                occupancy.SweepDeviceLocked(d, now);

                // 幂等重放
                if (d.Foreground != null && d.Foreground.RequestId == requestId &&
                    d.Foreground.Identity?.OwnerStamp == caller.OwnerStamp)
                {
                    token = d.Foreground.Token;
                    break;
                }

                if (d.Closing || table.AutoClosing.Contains(deviceKey))
                    return Reply.Fail("busy", $"模拟器 {deviceKey} 正在关闭中");

                if (d.HumanHold)
                    return Reply.Fail("busy", $"用户已开启「持续接管」{deviceKey}，请先在气泡点击「还给 AI」");

                int hWait = human.HumanPauseWaitLocked(d, now);
                if (hWait > 0)
                {
                    string ask = "";
                    if (consent == null)
                    {
                        (ask, consent) = human.AskHumanConsentLocked(d, caller, label ?? "领用设备", now);
                        if (consent != null) continue;   // 用户正在看这次申请：放开锁等结果
                    }
                    return new { ok = false, state = "paused", paused = true, retry_after = hWait, device = deviceKey, reason = $"用户在模拟器画面内动过手，AI 暂停，{hWait} 秒后恢复{ask}" };
                }

                if (d.Foreground != null)
                {
                    bool sameOwner = Occupancy.SameActor(d.Foreground.Identity, caller);
                    bool samePaneImplicit = !d.Foreground.IsExplicit &&
                        !string.IsNullOrEmpty(caller.Pane) && d.Foreground.Identity?.Pane == caller.Pane;
                    if (isUpdate && !d.Foreground.IsExplicit && (sameOwner || samePaneImplicit))
                    {
                        // 根治「自己让行自己」：AI 窗口手动启动高优更新脚本时，隐式占用平滑移交给更新租约！
                        Log.Line($"控制面 {deviceKey}：高优更新「{label}」平滑接管同窗隐式占用");
                        occupancy.DropForegroundLocked(d, $"同一窗口的游戏更新「{label}」接手");
                    }
                    else if (isUpdate && !d.Foreground.IsUpdatePriority)
                    {
                        // 温和抢占：先标 Preemption（立刻阻止原 AI 新写入并通知原窗口），等 30 秒或等它释放
                        if (d.Preemption == null || d.Preemption.Requester.OwnerStamp != caller.OwnerStamp)
                        {
                            d.Preemption = new PendingPreemption
                            {
                                Requester = caller,
                                Label = label,
                                RequestedAt = now,
                                Deadline = now.AddSeconds(cfg.PreemptionWaitSeconds),
                            };
                            notifyPane = d.Foreground.Identity?.Pane;
                            notifyMsg = $"【EmuWarden 游戏更新通知】（模拟器管家自动发送，不是用户说的话）高优更新任务「{label}」需要接管 {deviceKey}，请暂停写入并尽快调用 emuwarden.release 释放；若 30 秒内未让出将自动强抢。";
                            Log.Line($"控制面 {deviceKey}：高优更新「{label}」向 {d.Foreground.Identity?.FormatWho()} 发起 30 秒温和抢占");
                            FlushNotify(); // 立刻投递，别等循环末尾——那里到不了

                        }
                        if (now >= d.Preemption.Deadline)
                        {
                            Log.Line($"控制面 {deviceKey}：温和抢占 30 秒到点，强制接管 {d.Foreground.Identity?.FormatWho()}");
                            book.Audit.Add(AuditLog.Force, deviceKey, label, $"游戏更新等满 {cfg.PreemptionWaitSeconds:0} 秒后强行接手；当时：{occupancy.UsersLocked(d, now)}", now);
                            occupancy.DropForegroundLocked(d, $"被游戏更新「{label}」强行接手");
                            d.Preemption = null;
                        }
                        else
                        {
                            needSleep = true;
                        }
                    }
                    else if (!sameOwner || (caller.ExplicitLeaseToken == null && d.Foreground.IsExplicit))
                    {
                        if (now >= deadline)
                        {
                            string holderWho = d.Foreground.Identity?.FormatWho() ?? d.Foreground.Label;
                            int idleMins = Math.Max(0, (int)Math.Floor((now - d.Foreground.LastActivityAt).TotalMinutes));
                            return new
                            {
                                ok = false,
                                state = "busy",
                                device = deviceKey,
                                owner = holderWho,
                                idle_minutes = idleMins,
                                reason = $"当前由 {holderWho} 占用（已空闲 {idleMins} 分钟），请先联系对方释放或等待",
                            };
                        }
                        needSleep = true;
                    }
                    else
                    {
                        // 同一个占用者升级成显式租约
                        d.Foreground.Trace = trace;
                        d.Foreground.IsExplicit = true;
                        d.Foreground.IsUpdatePriority = isUpdate;
                        d.Foreground.Label = label;
                        d.Foreground.RequestId = requestId;
                        d.Foreground.LastContactAt = now;
                        d.Foreground.LastActivityAt = now;
                        table.Dirty = true;
                        book.Audit.Add(AuditLog.Hold, deviceKey, d.Foreground.Identity?.FormatWho() ?? label, $"显式领用（{label}）", now);
                        token = d.Foreground.Token;
                        break;
                    }
                }

                if (!needSleep && d.Foreground == null)
                {
                    if (!table.TryHoldRangeLocked(deviceKey))
                    {
                        if (now >= deadline) return Reply.Fail("busy", "计划任务或外部维护锁正在使用该设备");
                        needSleep = true;
                    }
                    else
                    {
                        string tok = Guid.NewGuid().ToString("N");
                        d.Preemption = null;
                        d.AutoCloseDeadline = null;
                        d.HiddenByUser = false;
                        d.LastAnyActivityAt = now;
                        d.Foreground = new ForegroundHolder
                        {
                            Trace = trace,
                            Token = tok,
                            IsExplicit = true,
                            IsUpdatePriority = isUpdate,
                            Identity = new ClientIdentity
                            {
                                Kind = caller.Kind,
                                ActorKey = "lease:" + tok,
                                DisplayName = label,
                                Pane = caller.Pane,
                                Place = caller.Place,
                                ViaScript = caller.ViaScript,
                                ClientStamp = caller.ClientStamp,
                                OwnerStamp = caller.OwnerStamp,
                                AiClientStamp = caller.AiClientStamp,
                                ExplicitLeaseToken = tok,
                                IsUpdatePriority = isUpdate,
                                Lineage = caller.Lineage,
                                ChainText = caller.ChainText,
                            },
                            Label = label,
                            RequestId = requestId,
                            AcquiredAt = now,
                            LastActivityAt = now,
                            LastContactAt = now,
                            LastAction = isUpdate ? "游戏更新接管" : "领用设备",
                        };
                        table.Dirty = true;
                        Log.Line($"控制面 {deviceKey}：{d.Foreground.Identity.FormatWho()} 领用成功（priority={priority ?? "normal"}）");
                        book.Audit.Add(AuditLog.Hold, deviceKey, d.Foreground.Identity.FormatWho(), isUpdate ? "游戏更新领用" : "显式领用", now);
                        token = tok;
                        startNow = startIfOff;
                        break;
                    }
                }

                if (needSleep && table.Now() >= deadline)
                {
                    FlushNotify();
                    if (isUpdate && d.Preemption != null)
                    {
                        int left = Math.Max(1, (int)Math.Ceiling((d.Preemption.Deadline - table.Now()).TotalSeconds));
                        string told = d.Preemption.Notified ? "已通知原窗口让行"
                            : string.IsNullOrEmpty(d.Foreground?.Identity?.Pane) ? "原窗口没有可通知的途径，已暂停它的新写入"
                            : "正在通知原窗口让行，已暂停它的新写入";
                        return new { ok = false, state = "preempting", device = deviceKey, retry_after = left, reason = $"{told}，约 {left} 秒后可强抢，请稍候重试" };
                    }
                    return Reply.Fail("busy", "等待设备释放超时");
                }
            }

            FlushNotify();
            if (!needSleep) break;
            Thread.Sleep(200);
        }

        // 查开没开、查地址、开机都在锁外，避免卡住网关和界面
        var w = catalog.Find(deviceKey);
        if (w != null || !startNow) return AcquireReply(deviceKey, token, w, started: false);

        string startErr = power.StartOwned(deviceKey, isUpdate, $"领用 PID {caller.ClientStamp?.Pid}");
        if (startErr != null)
        {
            var bootingWin = catalog.Find(deviceKey);
            lock (table.Gate)
            {
                var d0 = table.GetOrCreate(deviceKey);
                if (bootingWin == null)
                {
                    // 真没起来：把刚占上的租约退回去，别留个幽灵占用等 45 秒心跳超时才被回收
                    if (d0.Foreground != null && d0.Foreground.RequestId == requestId)
                        occupancy.DropForegroundLocked(d0, "开机失败");
                    Log.Line($"控制面 {deviceKey}：开机失败，已退回租约——{startErr}");
                    return Reply.Fail("start_failed", startErr);
                }
                // 进程起来了，只是系统还没就绪：租约留着，让调用方拿同一个 request_id 稍后重试
                d0.InstanceStamp = table.StampOf(bootingWin.Pid);
                d0.Hwnd = bootingWin.Hwnd;
                d0.DisplayName = bootingWin.Name;
                d0.LastAnyActivityAt = table.Now();
                d0.AutoCloseDeadline = null;
                table.Dirty = true;
                Log.Line($"控制面 {deviceKey}：模拟器已在启动，系统还没就绪——{startErr}");
                return new
                {
                    ok = false,
                    state = "starting",
                    device = deviceKey,
                    lease = d0.Foreground != null ? deviceKey + "/" + d0.Foreground.Token : null,
                    retry_after = 15,
                    reason = $"模拟器已在启动，系统还没就绪（{startErr}），用同一个 request_id 稍后重试",
                };
            }
        }
        var startedWin = catalog.Find(deviceKey);
        lock (table.Gate)
        {
            var d = table.GetOrCreate(deviceKey);
            if (startedWin != null)
            {
                d.InstanceStamp = table.StampOf(startedWin.Pid);
                d.Hwnd = startedWin.Hwnd;
                d.DisplayName = startedWin.Name;
            }
            d.LastAnyActivityAt = table.Now();
            table.Dirty = true;
        }
        return AcquireReply(deviceKey, token, startedWin, started: true);
    }

    /// <summary>领到了。查地址要等外部命令，在锁外做；查完再进锁核对，这期间占用可能已被收走。</summary>
    object AcquireReply(string deviceKey, string token, TargetResolver.EmuWindow w, bool started)
    {
        string serial = catalog.SerialOf(deviceKey, w, latest: true);
        lock (table.Gate)
        {
            if (!table.Devices.TryGetValue(deviceKey, out var d) || d.Foreground?.Token != token)
                return Reply.Fail("busy", $"刚领到 {deviceKey}，占用就被收走了（被强制释放、关机或游戏更新接手），请重新领用");
            return new
            {
                ok = true,
                state = "acquired",
                device = deviceKey,
                lease = deviceKey + "/" + token,
                token,
                owner = d.Foreground.Identity?.FormatWho() ?? d.Foreground.Label,
                running = w != null,
                started,
                hwnd = w?.Hwnd.ToInt64() ?? 0,
                pid = w?.Pid ?? 0,
                serial,
                memory_hint = d.MemoryHint,
            };
        }
    }

    public object Heartbeat(string deviceKey, string leaseToken, ClientIdentity caller)
    {
        lock (table.Gate)
        {
            if (!table.Devices.TryGetValue(deviceKey, out var d) || d.Foreground == null)
                return Reply.Fail("released", "该设备当前无有效占用");
            if (leaseToken != null && d.Foreground.Token != leaseToken)
                return Reply.Fail("invalid_lease", "使用编号已失效");
            if (leaseToken == null && !Occupancy.SameActor(d.Foreground.Identity, caller))
                return Reply.Fail("invalid_lease", "调用方不是当前持有者");
            d.Foreground.LastContactAt = table.Now();
            return new { ok = true, state = "renewed", device = deviceKey };
        }
    }

    public object Release(string deviceKey, string leaseToken, ClientIdentity caller, bool close)
    {
        TargetResolver.EmuWindow winToClose = null;
        string targetKey = deviceKey;
        var running = close ? catalog.Running() : null;   // 要关机才查，在锁外查好
        lock (table.Gate)
        {
            var targets = new List<DeviceState>();
            if (!string.IsNullOrEmpty(deviceKey))
            {
                if (table.Devices.TryGetValue(deviceKey, out var d)) targets.Add(d);
            }
            else
            {
                // 未指定 device 时，释放当前窗口持有的所有设备
                targets.AddRange(table.Devices.Values.Where(d => d.Foreground != null && Occupancy.SameActor(d.Foreground.Identity, caller)));
            }

            // 指定设备要求关机、此刻又没人占用（比如刚释放过）：按实际开没开回执，开着就按关机的安全条件关
            if (close && !string.IsNullOrEmpty(deviceKey) &&
                (targets.Count == 0 ? DeviceCatalog.IsKey(deviceKey) : targets[0].Foreground == null))
            {
                winToClose = running.GetValueOrDefault(deviceKey);
                if (winToClose != null)
                {
                    var d = table.GetOrCreate(deviceKey);
                    var now = table.Now();
                    occupancy.SweepDeviceLocked(d, now);
                    // 计划任务持着设备锁时同样不能关（与空闲自动关机一致）
                    using var guard = deviceKey.StartsWith("test:") ? null : table.LockDevice(deviceKey);
                    if (d.Closing || table.AutoClosing.Contains(deviceKey) || d.HumanHold || human.HumanPauseWaitLocked(d, now) > 0 ||
                        Occupancy.HasActiveReadersLocked(d, now) || d.Preemption != null || (guard == null && !deviceKey.StartsWith("test:")))
                        return new { ok = true, state = "released", device = deviceKey, outcome = "preserved_busy", reason = "仍有后台只读、人工操作、更新或维护任务，或正在关机，未关机" };
                    d.Closing = true;
                }
            }
            else if (targets.Count == 0)
                return new { ok = true, state = "released", device = deviceKey, outcome = "already_released" };

            if (targets.Count > 1 && close)
                return Reply.Fail("invalid", "指定关机时必须写明具体设备编号（如 ld:0）");

            foreach (var d in targets)
            {
                if (d.Foreground == null) continue;
                bool tokenMatch = !string.IsNullOrEmpty(leaseToken) && d.Foreground.Token == leaseToken;
                bool actorMatch = string.IsNullOrEmpty(leaseToken) && Occupancy.SameActor(d.Foreground.Identity, caller);
                if (!tokenMatch && !actorMatch)
                {
                    if (!string.IsNullOrEmpty(deviceKey))
                        return Reply.Fail("invalid_lease", $"设备 {deviceKey} 当前由 {d.Foreground.Identity?.FormatWho()} 占用，你无权释放");
                    continue;
                }
                if (d.Foreground.InFlight > 0)
                    return Reply.Fail("busy", "仍有在途操作尚未结束，稍后再释放");

                Log.Line($"控制面 {d.DeviceKey}：{d.Foreground.Identity?.FormatWho()} 已释放");
                occupancy.DropForegroundLocked(d, close ? "主动释放并关机" : "主动释放");
                d.Preemption = null;
                targetKey = d.DeviceKey;

                if (close)
                {
                    var now = table.Now();
                    if (d.HumanHold || human.HumanPauseWaitLocked(d, now) > 0 || Occupancy.HasActiveReadersLocked(d, now))
                        return new { ok = true, state = "released", device = d.DeviceKey, outcome = "preserved_busy", reason = "仍有后台只读或人工操作，仅释放前台未关机" };
                    winToClose = running.GetValueOrDefault(d.DeviceKey);
                    if (winToClose != null) d.Closing = true;
                }
            }
        }

        if (winToClose == null)
            return new { ok = true, state = "released", device = targetKey, outcome = close ? "already_offline" : "left_running" };

        string err = power.StopOwned(targetKey, winToClose, false, $"释放 PID {caller?.ClientStamp?.Pid}");
        lock (table.Gate)
        {
            if (table.Devices.TryGetValue(targetKey, out var d)) d.Closing = false;
            if (err == null && table.Devices.TryGetValue(targetKey, out var d2)) occupancy.ResetDeviceOnStoppedLocked(d2);
        }
        return err == null
            ? new { ok = true, state = "released", device = targetKey, outcome = "closed" }
            : new { ok = false, state = "close_unconfirmed", device = targetKey, reason = err };
    }

    /// <summary>放掉别的操作者的占用。用户自己点的连同持续接管和画面操作后的等待一起清掉；从控制管道来的不能动这两样。</summary>
    /// <param name="caller">经控制管道来的才有；用户点托盘为空。</param>
    public void ForceRelease(string deviceKey, ClientIdentity caller = null)
    {
        lock (table.Gate)
        {
            if (!table.Devices.TryGetValue(deviceKey, out var d)) return;
            string by = caller?.FormatWho() ?? "你（托盘）";
            book.Audit.Add(AuditLog.Force, deviceKey, by, $"强制释放；当时：{occupancy.UsersLocked(d, table.Now())}", table.Now());
            if (d.Foreground != null)
            {
                Log.Line($"强制释放 {deviceKey}：{by} 放掉了 {d.Foreground.Identity?.FormatWho()}");
                occupancy.DropForegroundLocked(d, $"被 {by} 强制释放");
            }
            d.Preemption = null;
            if (caller == null)
            {
                d.HumanHold = false;
                d.HumanLastInputAt = null;
                human.ClearConsentLocked(d, null);
            }
            table.DropRangeLocked(deviceKey);
            table.Dirty = true;
        }
    }

    public object ReadBegin(string deviceKey, ClientIdentity caller, string actionLabel = "读屏辅助")
    {
        if (!DeviceCatalog.IsKey(deviceKey))
            return Reply.Fail("invalid", "需要有效设备编号");
        var w = catalog.Find(deviceKey);
        if (w == null) return Reply.Fail("device_offline", "只读工具不会自动开机，请先启动模拟器");
        string token = Guid.NewGuid().ToString("N");
        var now = table.Now();
        caller = caller?.For(deviceKey);
        string memoryHint;
        lock (table.Gate)
        {
            var d = table.GetOrCreate(deviceKey);
            d.LastAnyActivityAt = now;
            d.AutoCloseDeadline = null;
            var trace = new OperationTrace(now, deviceKey, "read", caller: caller, action: actionLabel);
            if (d.Foreground != null && Occupancy.SameActor(d.Foreground.Identity, caller))
                d.Foreground.Trace = trace;
            Occupancy.TouchHolderLocked(d, caller, now);
            d.Readers["mcp:" + token] = new ReaderActivity
            {
                Trace = trace,
                Token = token,
                Identity = caller,
                Action = actionLabel,
                LastActivityAt = now,
                InFlight = 1,
                VendorFramesAtStart = d.VendorFrames,
            };
            memoryHint = d.MemoryHint;
        }
        return new { ok = true, state = "authorized", device = deviceKey, token, hwnd = w.Hwnd.ToInt64(), pid = w.Pid, serial = catalog.SerialOf(deviceKey, w, latest: true), memory_hint = memoryHint };
    }

    public object ReadEnd(string deviceKey, string token)
    {
        long vendorFrames = 0;
        lock (table.Gate)
        {
            if (table.Devices.TryGetValue(deviceKey ?? "", out var d) && d.Readers.TryGetValue("mcp:" + token, out var r))
            {
                r.InFlight = 0;
                r.LastActivityAt = table.Now();
                vendorFrames = d.VendorFrames - r.VendorFramesAtStart;
                Occupancy.TouchHolderLocked(d, r.Identity, r.LastActivityAt);
            }
        }
        // 这次读屏期间经网关走厂商接口取了几帧。0 就是画面来自设备上的 screencap
        return new { ok = true, state = "ended", vendor_frames = vendorFrames };
    }
}
