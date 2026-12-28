using System.Runtime.InteropServices;
using static EmuWarden.Native;

namespace EmuWarden;

/// <summary>
/// 用户本人是不是正用着：哪些点击和按键算数、暂停 30 秒、持续接管、「AI 申请使用」的问和答。
/// 不管占用，也不放行命令，只回答「人在不在用」。
/// </summary>
sealed class HumanUse(DeviceTable table, EmuConfig cfg, TargetResolver resolver, EventBook book)
{
    /// <summary>远程软件在场：落在画面里的模拟输入就是用户本人，也不自动关机。由后台观测器更新。</summary>
    public volatile bool RemotePresent;
    /// <summary>出现了还归不了类的模拟输入时叫观测器马上扫一次。</summary>
    internal Action RemoteScanWanted;

    // 模拟输入发生时远程软件还不在场：可能刚连上还没扫到，等下一轮扫完再定
    readonly Dictionary<string, (long Seq, bool Keyboard)> _pendingInjected = new();

    long _injectedSeq;
    internal const int DesktopToolShowSeconds = 10, DesktopToolLogSeconds = 60;
    internal Func<IntPtr, TargetResolver.EmuWindow> WindowOfOverride;
    internal Func<IntPtr, bool> ExactForeground = hwnd =>
        hwnd != IntPtr.Zero && GetAncestor(GetForegroundWindow(), GA_ROOT) == hwnd;

    public bool IsOwnOverlayHwnd(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        IntPtr root = GetAncestor(hwnd, GA_ROOT);
        lock (table.Gate)
        {
            foreach (var d in table.Devices.Values)
            {
                if (d.Ring?.Handle == root || d.Label?.Handle == root) return true;
                if (d.Buttons.Any(b => b.Handle == root)) return true;
            }
        }
        return false;
    }

    /// <summary>只在模拟器渲染画面内部点击/拖拽/滚轮或真正在前台打字时才计入人工使用，挪窗口/点标题栏/点气泡不算。</summary>
    public void OnHumanInput(IntPtr hwnd, POINT pt, bool keyboard)
    {
        if (ScreenDevice(hwnd, pt, keyboard) is not { } key) return;
        var now = table.Now();
        lock (table.Gate) HumanInputLocked(key, now, keyboard);
    }

    /// <summary>
    /// 模拟出来的点击和按键。远程软件在场就是用户本人；不在场记为桌面工具：
    /// 钩子拿不到是谁发的，所以只算有活动、记一笔，不暂停 AI，不动占用归属。
    /// </summary>
    public void OnInjectedInput(IntPtr hwnd, POINT pt, bool keyboard)
    {
        if (ScreenDevice(hwnd, pt, keyboard) is not { } key) return;
        var now = table.Now();
        lock (table.Gate)
        {
            if (RemotePresent)
            {
                HumanInputLocked(key, now, keyboard);
                return;
            }
            var d = table.GetOrCreate(key);
            d.LastAnyActivityAt = now;
            d.AutoCloseDeadline = null;
            long seq = Interlocked.Increment(ref _injectedSeq);
            // 保留最早那次的序号：一直在点也要能在下一轮扫完时定下来
            _pendingInjected[key] = (_pendingInjected.TryGetValue(key, out var p) ? p.Seq : seq, keyboard);
        }
        RemoteScanWanted?.Invoke();
    }

    /// <summary>
    /// 以输入法方式发来的字（VK_PACKET）。远程软件在场时是用户在那头打字；不在场多半是本机输入法，不理。
    /// </summary>
    public void OnInjectedText(IntPtr hwnd)
    {
        if (!RemotePresent || ScreenDevice(hwnd, default, true) is not { } key) return;
        var now = table.Now();
        lock (table.Gate) HumanInputLocked(key, now, true);
    }

    internal long RemoteScanBegin() => Interlocked.Read(ref _injectedSeq);

    /// <summary>观测器扫完一轮。扫描开始前就发生的模拟输入，到这时才能确定不是刚连上的远程。</summary>
    internal void RemoteScanEnd(long mark, bool present)
    {
        var now = table.Now();
        lock (table.Gate)
        {
            RemotePresent = present;
            foreach (var (key, p) in _pendingInjected.ToList())
            {
                if (!present && p.Seq > mark) continue;
                _pendingInjected.Remove(key);
                if (present) HumanInputLocked(key, now, p.Keyboard);
                else DesktopToolLocked(key, now, p.Keyboard);
            }
        }
    }

    /// <summary>这台关了，还没归类的模拟输入一起作废。</summary>
    public void ForgetInjectedLocked(string key) => _pendingInjected.Remove(key);

    /// <summary>这一下落在哪台模拟器的游戏画面里；不算数返回 null。</summary>
    string ScreenDevice(IntPtr hwnd, POINT pt, bool keyboard)
    {
        if (IsOwnOverlayHwnd(hwnd)) return null;
        var w = WindowOfOverride != null ? WindowOfOverride(hwnd) : resolver.WindowOf(hwnd);
        if (w == null || w.Hwnd == IntPtr.Zero) return null;
        if (keyboard ? !ExactForeground(w.Hwnd) : !InScreenArea(w.Hwnd, hwnd, pt)) return null;
        return TargetResolver.KeyOf(w);
    }

    void HumanInputLocked(string key, DateTime now, bool keyboard)
    {
        var d = table.GetOrCreate(key);
        // 用户又动手了：上一次「同意」到此为止，AI 要用得重新申请（申请冷却也一并清掉，好让它马上能问）
        bool hadPause = HumanPauseWaitLocked(d, now) > 0;
        d.HumanLastInputAt = now;
        if (!hadPause)
        {
            ClearConsentLocked(d, null);
            Log.Line($"人工暂停 {key}：起因是{(keyboard ? "按键" : "点画面")}");
        }
        d.LastAnyActivityAt = now;
        d.AutoCloseDeadline = null;
    }

    void DesktopToolLocked(string key, DateTime now, bool keyboard)
    {
        var d = table.GetOrCreate(key);
        d.DesktopToolAt = now;
        if (d.DesktopToolLoggedAt is DateTime t && (now - t).TotalSeconds < DesktopToolLogSeconds) return;
        d.DesktopToolLoggedAt = now;
        string action = keyboard ? "按键" : "点画面";
        string holder = d.Foreground?.Identity?.FormatWho() ?? d.Foreground?.Label;
        book.RecordEvent("桌面工具", key, action, "只记录，不拦");
        book.NoteBypass(key, "桌面工具", $"模拟{action}{(holder != null ? $"，当时 {holder} 占用中" : "")}");
        Log.Line($"桌面工具 {key}：有程序在模拟{action}，只记录不拦" + (holder != null ? $"（当前占用：{holder}）" : ""));
    }

    internal Func<IntPtr, IntPtr, POINT, bool> InScreenArea = (top, under, pt) =>
    {
        if (under == top) return false;
        IntPtr screen = IntPtr.Zero;
        long best = 0;
        EnumChildWindows(top, (h, _) =>
        {
            if (IsWindowVisible(h) && GetWindowRect(h, out var r))
            {
                long area = (long)(r.Right - r.Left) * (r.Bottom - r.Top);
                if (area > best) { best = area; screen = h; }
            }
            return true;
        }, IntPtr.Zero);
        return screen != IntPtr.Zero && GetWindowRect(screen, out var box) &&
               pt.X >= box.Left && pt.X < box.Right && pt.Y >= box.Top && pt.Y < box.Bottom;
    };

    [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc cb, IntPtr l);

    /// <summary>从控制管道来的「持续接管」：谁都可以替用户开；解除只有用户本人在气泡或托盘上能做。</summary>
    internal object HoldForUser(string deviceKey, ClientIdentity caller)
    {
        lock (table.Gate)
        {
            if (table.GetOrCreate(deviceKey).HumanHold)
            {
                book.RecordBlock(caller.FormatWho(), deviceKey, "解除持续接管", "只有你本人能在气泡或托盘上解除");
                return Reply.Fail("user_only", $"用户正在持续接管 {deviceKey}，只有用户本人能在气泡或托盘上点「还给 AI」解除");
            }
            bool hold = ToggleHumanHold(deviceKey);
            book.Audit.Add(AuditLog.Force, deviceKey, caller.FormatWho(), "从命令行开了「持续接管」", table.Now());
            return new { ok = true, state = "ok", device = deviceKey, human_hold = hold };
        }
    }

    /// <summary>用户本人点气泡或托盘。</summary>
    public bool ToggleHumanHold(string deviceKey)
    {
        lock (table.Gate)
        {
            var d = table.GetOrCreate(deviceKey);
            d.HumanHold = !d.HumanHold;
            var now = table.Now();
            d.LastAnyActivityAt = now;
            if (d.HumanHold)
            {
                d.AutoCloseDeadline = null;
                ClearConsentLocked(d, "用户改为持续接管");
                Log.Line($"气泡 {deviceKey}：用户开启了「持续接管」");
            }
            else
            {
                d.HumanLastInputAt = null;
                ClearConsentLocked(d, null);
                Log.Line($"气泡 {deviceKey}：用户点击了「还给 AI」");
            }
            table.Dirty = true;
            return d.HumanHold;
        }
    }

    /// <summary>用户点了气泡上的「同意」：立刻解除人工暂停，挂着等结果的命令随即执行。</summary>
    public bool GrantHumanConsent(string deviceKey)
    {
        lock (table.Gate)
        {
            if (!table.Devices.TryGetValue(deviceKey, out var d) || d.Consent == null) return false;
            string who = d.Consent.Requester?.FormatWho() ?? "AI";
            d.Consent = null;
            d.ConsentMuteUntil = null;
            d.HumanLastInputAt = null;          // 人工暂停到此为止
            d.LastAnyActivityAt = table.Now();
            d.AutoCloseDeadline = null;
            table.Dirty = true;
            Log.Line($"气泡 {deviceKey}：用户同意把 {deviceKey} 交给 {who}");
            return true;
        }
    }

    /// <summary>用户点了气泡上的「拒绝」：人工暂停重新起算，一段时间内不再弹申请。</summary>
    public bool DenyHumanConsent(string deviceKey)
    {
        lock (table.Gate)
        {
            if (!table.Devices.TryGetValue(deviceKey, out var d) || d.Consent == null) return false;
            var now = table.Now();
            string who = d.Consent.Requester?.FormatWho() ?? "AI";
            d.Consent = null;
            d.ConsentMuteUntil = now.AddSeconds(cfg.ConsentDenyCooldownSeconds);
            d.HumanLastInputAt = now;           // 人还在用，暂停重新起算
            d.LastAnyActivityAt = now;
            d.AutoCloseDeadline = null;
            table.Dirty = true;
            Log.Line($"气泡 {deviceKey}：用户拒绝了 {who} 的接管申请（{cfg.ConsentDenyCooldownSeconds:0} 秒内不再弹）");
            return true;
        }
    }

    public int HumanPauseWaitLocked(DeviceState d, DateTime now)
    {
        if (d.HumanLastInputAt is not DateTime t) return 0;
        double left = cfg.HumanPauseSeconds - (now - t).TotalSeconds;
        if (left <= 0) { d.HumanLastInputAt = null; ClearConsentLocked(d, null); return 0; }
        return (int)Math.Ceiling(left);
    }

    /// <summary>用户本人是不是正用着这台：开着持续接管，或刚在画面里操作过还没过等待时间。没有返回 null。</summary>
    public (string Why, string Reason, string Then)? UserBusyLocked(DeviceState d, DateTime now)
    {
        if (d.HumanHold)
            return ("你在持续接管", $"用户正在持续接管 {d.DeviceKey}", "等用户在气泡或托盘上点「还给 AI」");
        if (HumanPauseWaitLocked(d, now) is > 0 and var wait)
            return ("你刚在画面里操作过", $"用户刚在 {d.DeviceKey} 画面里操作过", $"{wait} 秒后没有新操作再试");
        return null;
    }

    public void ClearConsentLocked(DeviceState d, string why)
    {
        if (d.Consent != null && why != null)
            Log.Line($"气泡 {d.DeviceKey}：撤掉 {d.Consent.Requester?.FormatWho() ?? "AI"} 的接管申请（{why}）");
        d.Consent = null;
        d.ConsentMuteUntil = null;
    }

    /// <summary>申请到点没人理：按原逻辑继续等，并进入冷却，免得 AI 每次重试都弹一次。</summary>
    void ExpireConsentLocked(DeviceState d, DateTime now)
    {
        if (d.Consent == null) return;
        Log.Line($"气泡 {d.DeviceKey}：{d.Consent.Requester?.FormatWho() ?? "AI"} 的接管申请没人理，继续等人工暂停结束");
        d.Consent = null;
        d.ConsentMuteUntil = now.AddSeconds(cfg.ConsentIgnoreCooldownSeconds);
    }

    public int ConsentWaitLocked(DeviceState d, DateTime now)
    {
        if (d.Consent == null) return 0;
        if (d.Consent.Requester != null && !ProcessStamp.IsAlive(d.Consent.Requester.OwnerStamp, table.StampOf))
        {
            ClearConsentLocked(d, "发起方已退出");
            return 0;
        }
        double left = (d.Consent.Deadline - now).TotalSeconds;
        if (left <= 0) { ExpireConsentLocked(d, now); return 0; }
        return (int)Math.Ceiling(left);
    }

    /// <summary>
    /// 人工暂停挡住 AI 时调用：该弹就在气泡上弹一次申请。Note 是附加说明（不弹就是空串）；
    /// Mine 非空 = 用户正在看本调用方的申请，调用方要挂着等，走时调 LeaveConsent。
    /// </summary>
    public (string Note, PendingConsent Mine) AskHumanConsentLocked(DeviceState d, ClientIdentity caller, string action, DateTime now)
    {
        if (d.HumanHold || caller == null) return ("", null);
        // 设备本来就被别的窗口占着：用户同意了也轮不到这个 AI，别拿这种申请打扰
        if (d.Foreground != null && !Occupancy.SameActor(d.Foreground.Identity, caller)) return ("", null);
        int waiting = ConsentWaitLocked(d, now);
        if (waiting > 0)
        {
            if (!Occupancy.SameActor(d.Consent.Requester, caller))
                return ("；用户正在看另一个任务的接管申请，稍后再试", null);
            d.Consent.Waiters++;
            return ($"；已在气泡上向用户申请接管，还有 {waiting} 秒看点不点「同意」", d.Consent);
        }
        if (d.ConsentMuteUntil is DateTime m && now < m) return ("", null);

        d.Consent = new PendingConsent
        {
            DeviceKey = d.DeviceKey,
            Requester = caller,
            Action = action,
            RequestedAt = now,
            Deadline = now.AddSeconds(cfg.ConsentPromptSeconds),
            Waiters = 1,
        };
        Log.Line($"气泡 {d.DeviceKey}：{caller.FormatWho()} 申请接管（{action}），等用户 {cfg.ConsentPromptSeconds:0} 秒");
        return ("；已在模拟器上方气泡弹出「AI 申请使用」", d.Consent);
    }

    /// <summary>申请还挂在气泡上没出结果（同意、拒绝、到点、暂停自己结束都算出了结果）。</summary>
    internal bool IsConsentPending(PendingConsent consent)
    {
        var now = table.Now();
        lock (table.Gate)
        {
            if (!table.Devices.TryGetValue(consent.DeviceKey, out var d)) return false;
            if (ReferenceEquals(d.Consent, consent) && HumanPauseWaitLocked(d, now) > 0) ConsentWaitLocked(d, now);
            return ReferenceEquals(d.Consent, consent);
        }
    }

    /// <summary>一条挂着的命令不等了。最后一条走时申请还没结果就撤掉，免得用户点了同意却没东西可放行。</summary>
    internal void LeaveConsent(PendingConsent consent, string why)
    {
        lock (table.Gate)
        {
            if (table.Devices.TryGetValue(consent.DeviceKey, out var d) && ReferenceEquals(d.Consent, consent) && --consent.Waiters <= 0)
                ClearConsentLocked(d, why);
        }
    }

    /// <summary>按开机时长算的兜底时限：墙上时钟被往回拨也不会一直挂着。</summary>
    internal long ConsentWaitLimit() => Environment.TickCount64 + (long)((cfg.ConsentPromptSeconds + 1) * 1000);

    /// <summary>挂着等用户对这条申请的回应（最长就是申请的时限）。返回 false = 等的人自己没了。</summary>
    public bool AwaitConsent(PendingConsent consent, ClientIdentity caller)
    {
        bool gone = false;
        long limit = ConsentWaitLimit();
        while (IsConsentPending(consent) && Environment.TickCount64 < limit)
        {
            gone = caller.ClientStamp != null && !ProcessStamp.IsAlive(caller.ClientStamp, table.StampOf);
            if (gone) break;
            Thread.Sleep(100);
        }
        LeaveConsent(consent, gone ? "发起方已退出" : "等待超时");
        return !gone;
    }
}
