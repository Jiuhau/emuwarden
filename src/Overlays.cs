using static EmuWarden.Native;

namespace EmuWarden;

static class Theme
{
    public static Color Of(ActorKind k) => k switch
    {
        ActorKind.Claude => Color.FromArgb(255, 138, 61),
        ActorKind.Codex => Color.FromArgb(61, 139, 255),
        ActorKind.Dsh => Color.FromArgb(160, 102, 255),
        ActorKind.Agy => Color.FromArgb(20, 184, 166),
        ActorKind.Kimi => Color.FromArgb(58, 179, 234),
        ActorKind.Remote => Color.FromArgb(255, 79, 163),
        ActorKind.Script => Color.FromArgb(245, 196, 0),
        ActorKind.Manual => Color.FromArgb(46, 204, 113),
        ActorKind.Injected => Color.FromArgb(0, 209, 209),
        ActorKind.Test => Color.FromArgb(124, 140, 255),
        ActorKind.Human => Color.FromArgb(245, 246, 250),
        _ => Color.FromArgb(130, 140, 155),
    };

    public static readonly Color Conflict = Color.FromArgb(255, 48, 48);
    public static readonly Color IdleCapsule = Color.FromArgb(68, 74, 84);
    public static readonly Color AutoClose = Color.FromArgb(95, 102, 114);
    public static readonly Color UpdateWarn = Color.FromArgb(255, 92, 64);
}

/// <summary>
/// v2 桌面光圈与气泡渲染器：
/// - 光圈鼠标穿透；上方气泡实时显示「谁在用 · 正在做什么」+ 并发只读数；
/// - 极简交互胶囊按钮：「持续接管 / 还给 AI」，仅在自动关机倒计时出现「取消关机」；
/// - 降频刷新：无可见窗口时低开销休眠，动画脉冲只调 SetAlpha。
/// </summary>
sealed class OverlayRenderer
{
    internal const int FastIntervalMs = 15;
    internal const int PulseIntervalMs = 50;
    internal const int IdleIntervalMs = 250;
    internal const int FastHoldMs = 380;
    // 前台持有者闲置满 5 分钟，仅切换气泡文案，租约仍有效。
    const double IdleHolderLabelSeconds = 5 * 60;

    readonly DeviceManager _mgr;
    bool _hasPulse;
    long _fastUntilTick;
    DateTime _lastStaticDraw = DateTime.MinValue;

    internal Func<long> NowMs = () => Environment.TickCount64;

    public Color? TrayActiveColor { get; private set; }
    public bool IsFastTracking => NowMs() < _fastUntilTick;
    public int RecommendedIntervalMs => IsFastTracking ? FastIntervalMs : (_hasPulse ? PulseIntervalMs : IdleIntervalMs);
    public IReadOnlyList<TargetResolver.EmuWindow> LastWindows { get; private set; } = Array.Empty<TargetResolver.EmuWindow>();

    public OverlayRenderer(DeviceManager mgr)
    {
        _mgr = mgr;
    }

    public void NotifyMotion(int holdMs = FastHoldMs)
    {
        long until = NowMs() + holdMs;
        if (until > _fastUntilTick) _fastUntilTick = until;
    }

    internal void SetHasPulseForTest(bool hasPulse) => _hasPulse = hasPulse;

    internal bool ObserveBounds(DeviceState d, RECT bounds)
    {
        bool moved = d.LastBounds is RECT prev && !prev.SameAs(bounds);
        d.LastBounds = bounds;
        if (moved) NotifyMotion();
        return moved;
    }

    public void RenderTick()
    {
        if (_mgr.Paused)
        {
            TrayActiveColor = null;
            _hasPulse = false;
            LastWindows = Array.Empty<TargetResolver.EmuWindow>();
            return;
        }

        var now = DateTime.Now;
        var snaps = _mgr.SnapshotForUi();
        if (snaps.Count == 0)
        {
            TrayActiveColor = null;
            _hasPulse = false;
            LastWindows = Array.Empty<TargetResolver.EmuWindow>();
            return;
        }

        var wins = new List<TargetResolver.EmuWindow>(snaps.Count);
        bool anyPulse = false;
        Color? trayColor = null;
        DateTime newest = DateTime.MinValue;

        foreach (var snap in snaps)
        {
            wins.Add(snap.Window);
            var d = snap.State;
            var h = snap.Window.Hwnd;
            bool visible = h != IntPtr.Zero && IsWindowVisible(h) && !IsIconic(h) && !IsCloaked(h) && !d.HiddenByUser;
            if (!visible)
            {
                HideStateWindows(d);
                continue;
            }

            var visual = ComputeVisual(snap, now, ref anyPulse, ref trayColor, ref newest);
            DrawDevice(d, h, visual, now);
        }

        LastWindows = wins;
        _hasPulse = anyPulse;
        TrayActiveColor = trayColor;
        _lastStaticDraw = now;
    }

    internal sealed record ButtonSpec(BarButton Style, Action OnClick)
    {
        public string Id => Style.Id;
        public string Text => Style.Text;
    }

    internal sealed record DeviceVisual(
        bool ShowRing,
        Color RingColor,
        byte RingAlpha,
        string Bold,
        string Rest,
        Color LabelColor,
        List<ButtonSpec> Buttons,
        OccupancyBar Bar);

    static readonly Color IdleAccent = Color.FromArgb(148, 163, 184);
    static readonly Color IdleHolderAccent = Color.FromArgb(148, 163, 184);
    static readonly Color HumanAccent = Color.FromArgb(226, 232, 240);
    static readonly Color CountdownAccent = Color.FromArgb(251, 146, 60);

    internal DeviceVisual ComputeVisualForTest(DeviceSnapshot snap, DateTime now, out bool anyPulse, out Color? trayColor)
    {
        anyPulse = false;
        trayColor = null;
        DateTime newest = DateTime.MinValue;
        return ComputeVisual(snap, now, ref anyPulse, ref trayColor, ref newest);
    }

    DeviceVisual ComputeVisual(DeviceSnapshot snap, DateTime now, ref bool anyPulse, ref Color? trayColor, ref DateTime newest)
    {
        var d = snap.State;
        var fg = d.Foreground;
        var readers = snap.LiveReaders;
        // 右栏的补充说明：桌面工具在点放最前，窄窗口截断时先丢只读个数
        string desktop = snap.DesktopTool ? "桌面工具在点" : "";
        string readerSuffix = Join(desktop, readers.Count > 0 ? $"+{readers.Count} 后台只读" : "");

        // 按钮列表：始终有「持续接管 / 还给 AI」，倒计时期间加「取消关机」
        var buttons = new List<ButtonSpec>();
        if (d.HumanHold)
            buttons.Add(new(BarButton.ReleaseHuman(), () => _mgr.ToggleHumanHold(d.DeviceKey)));
        else
            buttons.Add(new(BarButton.HoldHuman(), () => _mgr.ToggleHumanHold(d.DeviceKey)));

        if (d.AutoCloseDeadline != null)
            buttons.Add(new(BarButton.CancelClose(), () => _mgr.CancelAutoClose(d.DeviceKey)));

        // 1. 人工持续接管
        if (d.HumanHold)
        {
            string rest = Join("AI 已锁定暂停", readerSuffix);
            var bar = new OccupancyBar(null, "接管中", "已锁定", readerSuffix,
                Headline: "已开启持续接管", Subline: "AI 已暂停操作",
                Icon: BarIcon.Hand, Accent: HumanAccent);
            return new(true, Theme.Of(ActorKind.Human), 215, "你已持续接管", rest, Theme.Of(ActorKind.Human), buttons, bar);
        }

        // 1.5 你在操作时 AI 想接管：弹「AI 申请使用」，同意就立刻交给它，不理会就按原来的继续等
        if (snap.ConsentSeconds > 0 && d.Consent != null)
        {
            anyPulse = true;
            var req = d.Consent.Requester;
            Color ask = req?.Color ?? Theme.Of(ActorKind.Claude);
            double tt = now.TimeOfDay.TotalSeconds;
            byte aAlpha = (byte)(185 + 70 * Math.Sin(tt * Math.PI * 2 * 1.2));
            var askButtons = new List<ButtonSpec>
            {
                new(BarButton.ConsentYes(), () => _mgr.GrantHumanConsent(d.DeviceKey)),
                new(BarButton.ConsentNo(), () => _mgr.DenyHumanConsent(d.DeviceKey)),
            };
            string asker = req?.FormatWho() ?? "AI";
            string sub = Join($"{asker} 要用模拟器", d.Consent.Action);
            string rest = Join(sub, $"{snap.ConsentSeconds} 秒内不点就当没看见，它继续等");
            trayColor = ask;
            var bar = new OccupancyBar(null, "申请中", $"{snap.ConsentSeconds} 秒后继续等待", readerSuffix,
                Headline: "AI 申请使用", Subline: Join(asker, d.Consent.Action),
                Icon: BarIcon.Ask, Accent: ask);
            return new(true, ask, aAlpha, "AI 申请使用", rest, ask, askButtons, bar);
        }

        // 2. 人工画面内点击 30 秒临时暂停
        if (snap.HumanPauseSeconds > 0)
        {
            string who = fg != null ? $"已暂停 {fg.Identity?.FormatWho()}" : "检测到画面内操作";
            string rest = Join(who, $"{snap.HumanPauseSeconds} 秒后自动恢复", readerSuffix);
            var bar = new OccupancyBar(null, "暂停中", $"{snap.HumanPauseSeconds} 秒后恢复", readerSuffix,
                Headline: "人工操作中", Subline: who,
                Icon: BarIcon.Hand, Accent: HumanAccent);
            return new(true, Theme.Of(ActorKind.Human), 205, "人工操作中", rest, Theme.Of(ActorKind.Human), buttons, bar);
        }

        // 3. 高优游戏更新正在温和抢占
        if (d.Preemption != null)
        {
            anyPulse = true;
            int left = Math.Max(1, (int)Math.Ceiling((d.Preemption.Deadline - now).TotalSeconds));
            double t = now.TimeOfDay.TotalSeconds;
            byte alpha = (byte)(180 + 70 * Math.Sin(t * Math.PI * 2 * 1.1));
            string bold = "游戏更新等待接管";
            string sub = $"等待 {fg?.Identity?.FormatWho() ?? "当前任务"} 释放占用";
            string rest = $"{sub}（{left} 秒后可强制接管）";
            trayColor = Theme.UpdateWarn;
            var bar = new OccupancyBar(null, "抢占中", $"{left} 秒后可强制接管", readerSuffix,
                Headline: bold, Subline: sub,
                Icon: BarIcon.Update, Accent: Theme.UpdateWarn);
            return new(true, Theme.UpdateWarn, alpha, bold, rest, Theme.UpdateWarn, buttons, bar);
        }

        // 4. 有前台 AI 持有者
        if (fg != null)
        {
            Color col = fg.Identity?.Color ?? Theme.Of(ActorKind.Claude);
            var trace = fg.Trace;
            var task = OperatorInfo.For(fg.Identity, trace);
            string action = trace?.Action ?? fg.LastAction;
            var last = trace != null && trace.At > fg.LastActivityAt ? trace.At : fg.LastActivityAt;
            string who = task == null ? fg.Identity?.FormatWho() ?? fg.Label ?? "AI 任务" : "";
            bool activeNow = fg.InFlight > 0 || (now - last).TotalSeconds < 3.0;
            double t = now.TimeOfDay.TotalSeconds;
            byte alpha;
            string bold, rest;
            if (activeNow)
            {
                anyPulse = true;
                alpha = (byte)(185 + 65 * Math.Sin(t * Math.PI * 2 * 0.9));
                bold = who;
                rest = Join(action ?? "正在操作", readerSuffix);
            }
            else
            {
                alpha = 165;
                (bold, rest) = IdleHolderText(who, action, (now - last).TotalSeconds, readerSuffix);
            }
            if (fg.LastActivityAt > newest) { newest = fg.LastActivityAt; trayColor = col; }
            if (task != null)
            {
                rest = Join(task.Role, bold.Trim(), rest, fg.IsExplicit && fg.Label != task.Child ? fg.Label : null);
                bold = task.Selection;
            }
            double idle = (now - last).TotalSeconds;
            bool inactive = !activeNow && !snap.DesktopTool && idle >= IdleHolderLabelSeconds;
            string barState = inactive ? "闲置中" : "占用中";
            string barAction = (action ?? "使用中") + (activeNow ? "" : $"（{Ago(idle)}）");
            string barDetail = inactive ? Join("可直接操作", readerSuffix) : readerSuffix;
            var bar = task != null
                ? new OccupancyBar(task, barState, barAction, barDetail,
                    Icon: BarIcon.Monitor, Accent: inactive ? IdleHolderAccent : null)
                : new OccupancyBar(null, barState, barAction, barDetail,
                    Headline: fg.Identity?.FormatWho() ?? fg.Label ?? "前台占用",
                    Subline: fg.IsExplicit && !string.IsNullOrEmpty(fg.Label) && fg.Label != fg.Identity?.FormatWho()
                        ? fg.Label
                        : inactive ? "仍有占用 · 可直接操作" : "前台占用中",
                    Icon: BarIcon.Monitor, Accent: inactive ? IdleHolderAccent : null);
            return new(true, col, alpha, bold, rest, col, buttons, bar);
        }

        // 5. 无前台持有者，但有后台只读/逆向调试活动（如 读内存中 / 逆向调试中）
        if (readers.Count > 0)
        {
            anyPulse = true;
            var mainReader = readers.OrderByDescending(r => r.LastActivityAt).First();
            Color col = mainReader.Identity?.Color ?? Theme.Of(ActorKind.Agy);
            double t = now.TimeOfDay.TotalSeconds;
            byte alpha = (byte)(170 + 60 * Math.Sin(t * Math.PI * 2 * 0.6));
            string extra = readers.Count > 1 ? $"等 {readers.Count} 项并行" : "";
            string rest = Join(mainReader.Action ?? "只读中", extra, "后台只读（不占前台）");
            if (mainReader.LastActivityAt > newest) { newest = mainReader.LastActivityAt; trayColor = col; }
            var task = OperatorInfo.For(mainReader.Identity, mainReader.Trace);
            rest = Join(task?.Role, rest);
            string barDetail = Join(desktop, readers.Count > 1 ? $"{readers.Count} 项后台只读" : "不占前台");
            var bar = task != null
                ? new OccupancyBar(task, "只读", mainReader.Action ?? "只读中", barDetail,
                    Icon: BarIcon.Monitor, Accent: col)
                : new OccupancyBar(null, "只读", mainReader.Action ?? "只读中", barDetail,
                    Headline: mainReader.Identity?.FormatWho() ?? "只读任务",
                    Subline: string.IsNullOrEmpty(extra) ? "后台只读（不占前台）" : $"{extra} · 后台只读",
                    Icon: BarIcon.Monitor, Accent: col);
            return new(true, col, alpha, task?.Selection ?? mainReader.Identity?.FormatWho() ?? "只读任务", rest, col, buttons, bar);
        }

        // 6. 自动关机倒计时（最后 60 秒）
        if (d.AutoCloseDeadline is DateTime dl)
        {
            int left = Math.Max(1, (int)Math.Ceiling((dl - now).TotalSeconds));
            var bar = new OccupancyBar(null, "将关机", $"{left} 秒后关机", "",
                Headline: "空闲自动关机", Subline: "无操作及后台活动",
                Icon: BarIcon.Timer, Accent: CountdownAccent);
            return new(true, Theme.AutoClose, 160, "空闲无人使用", $"{left} 秒后自动关模拟器", Theme.AutoClose, buttons, bar);
        }

        if (snap.DesktopTool)
        {
            var desktopBar = new OccupancyBar(null, "空闲", desktop, "",
                Headline: desktop, Subline: "仅记录，不拦截 AI",
                Icon: BarIcon.Monitor, Accent: IdleAccent);
            return new(false, Theme.IdleCapsule, 0, desktop, "只记录，不拦 AI", Theme.IdleCapsule, buttons, desktopBar);
        }

        // 7. 纯空闲状态：不画光圈，使用统一深色大卡片「空闲」+ 独立「持续接管」图标按钮
        var idleBar = new OccupancyBar(null, "空闲", "无人占用", "",
            Headline: "空闲", Subline: "可直接操作或由 AI 接管",
            Icon: BarIcon.Idle, Accent: IdleAccent);
        return new(false, Theme.IdleCapsule, 0, "空闲", "可直接操作或由 AI 接管", Theme.IdleCapsule, buttons, idleBar);
    }

    void DrawDevice(DeviceState d, IntPtr h, DeviceVisual v, DateTime now)
    {
        var R = VisibleBounds(h);
        if (R.Width <= 0 || R.Height <= 0) return;
        ObserveBounds(d, R);
        float sc = ScaleOf(R);
        var bar = v.Bar;
        var layout = OccupancyBar.Fit(R.Width, sc, v.Buttons.Count);
        int G = (int)(22 * sc), gap = (int)(6 * sc);
        int ph = layout.Height;
        var mon = MonitorOf(R).rcMonitor;
        int sL = R.Left - mon.Left, sR = mon.Right - R.Right, sT = R.Top - mon.Top, sB = mon.Bottom - R.Bottom;
        int sides = (sL >= G / 2 ? 1 : 0) + (sR >= G / 2 ? 1 : 0) + (sT >= G / 2 ? 1 : 0) + (sB >= G / 2 ? 1 : 0);
        bool inner = sides < 2;
        string pos = !inner && sT >= ph + gap ? "above" : !inner && sB >= ph + gap ? "below" : "inside";
        bool zAbove = inner || pos == "inside" || d.AboveOnlyHwnd == h;
        int top = pos == "above" ? Math.Max(G, ph + gap + 2) : G;
        int bottom = pos == "below" ? Math.Max(G, ph + gap + 2) : G;
        int ox = R.Left - G, oy = R.Top - top, ow = R.Width + 2 * G, oh = R.Height + top + bottom;

        // 1. 光圈（纯空闲时隐藏，不浪费视觉）
        if (v.ShowRing)
        {
            d.Ring ??= new LayeredWindow(false);
            string ringKey = $"{R.Width}x{R.Height}|{sc}|{inner}|{pos}|{ph}|{v.RingColor.ToArgb()}";
            if (ringKey != d.RingKey)
            {
                d.RingKey = ringKey;
                d.Ring.Paint(ox, oy, ow, oh, (bits, _) =>
                    Painter.Ring(bits, ow, oh, G, top, G + R.Width, top + R.Height,
                        radius: inner ? 0 : 8 * sc, glow: G, line: 2.5f * sc, innerGlow: 16 * sc, v.RingColor, outer: true, inner: inner, dim: 1f));
            }
            d.Ring.Place(ox, oy, null);
            d.Ring.SetAlpha(v.RingAlpha);
        }
        else
        {
            d.Ring?.Hide();
        }

        // 2. 统一深色图标按钮组（每个按钮仍是独立分层窗口，只有按钮接收点击）
        string btnKey = string.Join("|", v.Buttons.Select(b => $"{b.Id}:{b.Text}:{b.Style.Accent.ToArgb()}:{b.Style.Icon}")) +
            $"|dark|{layout.ButtonWidth}|{ph}|{layout.Scale}|{layout.ButtonCount}";
        bool repaintBtns = btnKey != d.ButtonsKey || d.ButtonSizes == null || d.ButtonSizes.Count != v.Buttons.Count;
        List<Size> btnSizes;
        if (repaintBtns)
        {
            btnSizes = new List<Size>(v.Buttons.Count);
            for (int i = 0; i < v.Buttons.Count; i++)
                btnSizes.Add(new Size(layout.ButtonWidth, ph));
            d.ButtonSizes = btnSizes;
        }
        else
        {
            btnSizes = d.ButtonSizes;
        }
        int btnGap = layout.Gap;
        int totalBtnWidth = layout.ButtonsTotalWidth;
        if (d.Buttons.Count < v.Buttons.Count)
        {
            var more = new List<LayeredWindow>(d.Buttons);
            while (more.Count < v.Buttons.Count) more.Add(new LayeredWindow(false, clickable: true));
            d.Buttons = more;
        }
        for (int i = v.Buttons.Count; i < d.Buttons.Count; i++) d.Buttons[i].Hide();

        // 3. 上方统一深色分栏大卡片
        d.Label ??= new LayeredWindow(false);
        int ly = oy + (pos == "above" ? top - gap - ph : pos == "below" ? top + R.Height + gap : top + gap + (int)(inner ? 4 * sc : 0)) - 1;
        string labelKey = $"{bar}|{layout}";
        if (labelKey != d.LabelKey)
        {
            d.LabelKey = labelKey;
            d.LabelSize = new Size(layout.PanelWidth, ph);
            d.Label.Paint(ox + (ow - layout.Width) / 2, ly, layout.PanelWidth, ph, (_, g) => bar.Draw(g, layout));
        }

        int totalBarWidth = d.LabelSize.Width + totalBtnWidth;
        int lx = ox + (ow - totalBarWidth) / 2;
        d.Label.Place(lx, ly, null);
        d.Label.SetAlpha(255);

        d.ButtonsKey = btnKey;
        int bx = lx + d.LabelSize.Width + btnGap;
        for (int i = 0; i < v.Buttons.Count; i++)
        {
            var spec = v.Buttons[i];
            var win = d.Buttons[i];
            var sz = btnSizes[i];
            win.Clicked = spec.OnClick;
            int by = ly + (d.LabelSize.Height - sz.Height) / 2;
            if (repaintBtns)
                win.Paint(bx, by, sz.Width, sz.Height, (_, g) => OccupancyBar.DrawButton(g, layout, spec.Style));
            else
                win.Place(bx, by, null);
            win.SetAlpha(255);
            bx += sz.Width + btnGap;
        }

        // 4. 叠放 Z 序（支持 MuMu 管理员窗口正上方兜底）
        var stack = new List<LayeredWindow> { d.Label };
        for (int i = 0; i < v.Buttons.Count; i++) stack.Add(d.Buttons[i]);
        if (v.ShowRing && d.Ring != null) stack.Add(d.Ring);

        if (!Stack(h, zAbove, stack) && d.AboveOnlyHwnd != h)
        {
            d.AboveOnlyHwnd = h;
            Log.Line($"光圈 {d.DisplayName}：排不到模拟器下面（可能为管理员权限），改放正上方");
            Stack(h, true, stack);
        }

        string logKey = $"{bar.Info}|{bar.State}|{v.Bold}|{v.Rest}";
        if (d.LastLogKey != logKey && v.ShowRing)
        {
            d.LastLogKey = logKey;
            string source = bar.Info is { } info ? $"主 {info.Parent}" +
                (info.Child == null ? "" : $" → 子 {info.Child}") + " · " : "";
            Log.Line($"气泡 {d.DeviceKey}：{source}{v.Bold} · {v.Rest}");
        }
    }

    static void HideStateWindows(DeviceState d)
    {
        d.LastBounds = null;
        d.Ring?.Hide();
        d.Label?.Hide();
        foreach (var b in d.Buttons) b.Hide();
    }

    static bool Stack(IntPtr h, bool above, List<LayeredWindow> wins)
    {
        const uint F = SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER;
        if (!above)
        {
            IntPtr prev = h;
            bool ok = true;
            foreach (var w in wins) { if (NextShown(prev) != w.Handle) { ok = false; break; } prev = w.Handle; }
            if (ok) return true;
            prev = h;
            foreach (var w in wins) { if (!SetWindowPos(w.Handle, prev, 0, 0, 0, 0, F)) return false; prev = w.Handle; }
            return true;
        }
        bool okAbove = true;
        for (int i = 0; i < wins.Count; i++)
        {
            IntPtr want = i + 1 < wins.Count ? wins[i + 1].Handle : h;
            if (NextShown(wins[i].Handle) != want) { okAbove = false; break; }
        }
        if (okAbove) return true;

        var mine = wins.Select(w => w.Handle).ToHashSet();
        IntPtr anchor = GetWindow(h, GW_HWNDPREV);
        for (int tries = 0; tries < 64; tries++)
        {
            while (anchor != IntPtr.Zero && mine.Contains(anchor)) anchor = GetWindow(anchor, GW_HWNDPREV);
            if (anchor == IntPtr.Zero || (IsTopmost(anchor) && !IsTopmost(h))) { anchor = HWND_TOP; break; }
            if (SetWindowPos(wins[^1].Handle, anchor, 0, 0, 0, 0, F)) break;
            anchor = GetWindow(anchor, GW_HWNDPREV);
        }
        if (anchor == HWND_TOP && !IsTopmost(h))
        {
            for (int i = wins.Count - 1; i >= 0; i--)
            {
                SetWindowPos(wins[i].Handle, HWND_TOPMOST, 0, 0, 0, 0, F);
                SetWindowPos(wins[i].Handle, HWND_NOTOPMOST, 0, 0, 0, 0, F);
            }
            return true;
        }
        for (int i = wins.Count - 1; i >= 0; i--) SetWindowPos(wins[i].Handle, anchor, 0, 0, 0, 0, F);
        return true;
    }

    static IntPtr NextShown(IntPtr w)
    {
        for (int i = 0; i < 256; i++)
        {
            w = GetWindow(w, GW_HWNDNEXT);
            if (w == IntPtr.Zero || IsWindowVisible(w)) return w;
        }
        return IntPtr.Zero;
    }

    internal static (string Bold, string Detail) IdleHolderText(string who, string lastAction, double idleSeconds, string readerSuffix)
    {
        string lastStep = $"上一步：{lastAction ?? "使用中"}（{Ago(idleSeconds)}）";
        if (idleSeconds >= IdleHolderLabelSeconds)
            return (who + " 闲着", Join("占用登记还在", lastStep, "你可直接操作", readerSuffix));
        return (who + " 占用中", Join(lastStep, readerSuffix));
    }

    static string Join(params string[] parts) => string.Join(" · ", parts.Where(p => !string.IsNullOrEmpty(p)));

    static string Ago(double s) => s < 10 ? "刚刚" : s < 60 ? $"{(int)(s / 5) * 5} 秒前"
        : s < 3600 ? $"{(int)(s / 60)} 分钟前" : $"{(int)(s / 3600)} 小时前";
}

/// <summary>
/// 仅对已运行模拟器进程挂 EVENT_OBJECT_LOCATIONCHANGE 钩子（在 UI 线程消息循环上触发）：
/// 空闲时 0 轮询开销，窗口被拖动/缩放/最大化/贴边时立刻回调 UI 线程重定位光圈与气泡。
/// </summary>
sealed class WindowMotionWatcher : IDisposable
{
    readonly Action _onMoved;
    readonly WinEventDelegate _proc;
    readonly Dictionary<int, IntPtr> _hooksByPid = new();
    readonly HashSet<IntPtr> _watchedHwnds = new();
    volatile IntPtr[] _rootSnapshot = Array.Empty<IntPtr>();
    bool _disposed;

    public WindowMotionWatcher(Action onMoved)
    {
        _onMoved = onMoved;
        _proc = OnWinEvent;
    }

    public bool IsWatchedRoot(IntPtr root)
    {
        var snap = _rootSnapshot;
        for (int i = 0; i < snap.Length; i++)
            if (snap[i] == root) return true;
        return false;
    }

    public void SyncTargets(IReadOnlyList<TargetResolver.EmuWindow> wins)
    {
        if (_disposed) return;

        bool hwndsChanged = wins.Count != _watchedHwnds.Count;
        if (!hwndsChanged)
        {
            for (int i = 0; i < wins.Count; i++)
            {
                if (wins[i].Hwnd != IntPtr.Zero && !_watchedHwnds.Contains(wins[i].Hwnd))
                {
                    hwndsChanged = true;
                    break;
                }
            }
        }
        if (hwndsChanged)
        {
            _watchedHwnds.Clear();
            var roots = new List<IntPtr>(wins.Count);
            for (int i = 0; i < wins.Count; i++)
            {
                var h = wins[i].Hwnd;
                if (h == IntPtr.Zero) continue;
                if (_watchedHwnds.Add(h)) roots.Add(h);
            }
            _rootSnapshot = roots.ToArray();
        }

        var wantedPids = new HashSet<int>();
        for (int i = 0; i < wins.Count; i++)
            if (wins[i].Pid > 0 && wins[i].Hwnd != IntPtr.Zero) wantedPids.Add(wins[i].Pid);

        if (wantedPids.Count == _hooksByPid.Count && wantedPids.All(_hooksByPid.ContainsKey)) return;

        foreach (int oldPid in _hooksByPid.Keys.Where(p => !wantedPids.Contains(p)).ToList())
        {
            IntPtr hk = _hooksByPid[oldPid];
            if (hk != IntPtr.Zero) UnhookWinEvent(hk);
            _hooksByPid.Remove(oldPid);
        }

        foreach (int pid in wantedPids)
        {
            if (_hooksByPid.ContainsKey(pid)) continue;
            IntPtr hk = SetWinEventHook(
                EVENT_OBJECT_LOCATIONCHANGE, EVENT_OBJECT_LOCATIONCHANGE,
                IntPtr.Zero, _proc, (uint)pid, 0,
                WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
            if (hk != IntPtr.Zero) _hooksByPid[pid] = hk;
        }
    }

    void OnWinEvent(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        if (_disposed || idObject != OBJID_WINDOW || idChild != CHILDID_SELF || hwnd == IntPtr.Zero) return;
        if (!_watchedHwnds.Contains(hwnd)) return;
        _onMoved();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var hk in _hooksByPid.Values)
            if (hk != IntPtr.Zero) UnhookWinEvent(hk);
        _hooksByPid.Clear();
        _watchedHwnds.Clear();
        _rootSnapshot = Array.Empty<IntPtr>();
    }
}
