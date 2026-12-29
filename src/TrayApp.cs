using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Reflection;
using Microsoft.Win32;

namespace EmuWarden;

sealed class TrayApp : ApplicationContext
{
    public static string QuitEventName => AppPaths.Current.Scoped(@"Local\EmuWarden.Quit");
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string RunName = "EmuWarden";

    readonly EmuConfig _cfg;
    readonly TargetResolver _resolver = new();
    readonly DeviceManager _mgr;
    readonly AdbGateway _gateway;
    readonly ProcessObserver _observer;
    readonly BypassWatch _bypass;
    readonly OverlayRenderer _renderer;
    readonly WindowMotionWatcher _motionWatcher;
    readonly Control _ui = new();
    readonly NotifyIcon _tray;
    readonly System.Windows.Forms.Timer _timer = new() { Interval = OverlayRenderer.IdleIntervalMs };
    readonly Dictionary<int, Icon> _icons = new();
    readonly CancellationTokenSource _stop = new();
    InputHook _hook;
    WebApi _web;
    int _iconKey = int.MinValue;
    long _lastMaintenanceTick;
    long _lastRenderStamp;
    bool _rendering;

    public TrayApp(EmuConfig cfg)
    {
        _cfg = cfg;
        _ = _ui.Handle;
        _mgr = new DeviceManager(_cfg, _resolver);
        _gateway = new AdbGateway(_cfg, _mgr);
        _mgr.GatewayState = () => (_gateway.IsListening, _gateway.LastError);
        _observer = new ProcessObserver(_mgr);
        _renderer = new OverlayRenderer(_mgr);
        _motionWatcher = new WindowMotionWatcher(() => BoostMotion(renderNow: true));

        _mgr.Audit.Started(DateTime.Now, DateTime.Now - TimeSpan.FromMilliseconds(Environment.TickCount64));
        // 隔离实例（冒烟测试）不碰也不看本机别处的 adb
        if (AppPaths.Current.Instance == null)
        {
            _gateway.PortSetup = AdbPortSetup.FromSystem();
            _bypass = new BypassWatch(_cfg, _mgr, () => _gateway.ExtraPorts);
            _observer.OnConnections = _bypass.OnConnections;
            _bypass.Start();
        }
        _observer.Start();
        _gateway.Start();
        StartHook();

        _tray = new NotifyIcon { Visible = true, Text = "模拟器管家（EmuWarden）", Icon = IconFor(null) };
        _tray.ContextMenuStrip = BuildMenu();

        _timer.Tick += (_, _) =>
        {
            try
            {
                long nowTick = Environment.TickCount64;
                if (nowTick - _lastMaintenanceTick >= 200)
                {
                    _lastMaintenanceTick = nowTick;
                    _mgr.TickMaintenance();
                }
                RenderFrame();
            }
            catch (Exception ex) { Log.Error("主循环刷新异常", ex); }
        };
        _timer.Start();

        new Thread(WaitQuitSignal) { IsBackground = true, Name = "signals" }.Start();
        _ = Task.Run(() => ControlPipe.Serve(_mgr, stop: _stop.Token));
        StartWeb();

        // 睡眠唤醒和系统对时之后，墙上时钟会一次跳过去，醒来第一拍就可能判成空闲到点直接关机
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.TimeChanged += OnTimeChanged;

        if (AppPaths.Current.MissingEmulatorHint is { } hint)
        {
            Log.Line("[警告] " + hint);
            _tray.ShowBalloonTip(15000, "模拟器管家（EmuWarden）", hint, ToolTipIcon.Warning);
        }
        else if (_gateway.Warnings is { Count: > 0 } warnings)
        {
            string more = warnings.Count > 1 ? $"（另有 {warnings.Count - 1} 条见日志）" : "";
            _tray.ShowBalloonTip(15000, "模拟器管家（EmuWarden）", warnings[0] + more, ToolTipIcon.Warning);
        }

        Log.Cleanup();
        Log.Line($"—— EmuWarden v{Application.ProductVersion} 启动（pid={Environment.ProcessId}，网关={(_cfg.EnableGateway ? _cfg.GatewayPort : 0)}）——");
    }

    // 中控台插件页的数据接口。它起不来只记日志，网关、占用和开关机照常。
    void StartWeb()
    {
        if (!_cfg.EnableWeb) return;
        var paths = AppPaths.Current;
        _web = WebApi.TryStart(paths.DataDir, _cfg.WebPort, ConsoleView.Installed(paths.InstallRoot, () => _mgr.Status()));
        if (_web != null) ConsolePlugin.Attach(paths.DataDir, _web.Port);
    }

    void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume) _mgr.ResetTimers("系统从睡眠唤醒");
    }

    void OnTimeChanged(object sender, EventArgs e) => _mgr.ResetTimers("系统时间被修改");

    void Post(Action a)
    {
        try { _ui.BeginInvoke(a); } catch { }
    }

    void RenderFrame()
    {
        if (_rendering) return;
        _rendering = true;
        try
        {
            _lastRenderStamp = Stopwatch.GetTimestamp();
            _renderer.RenderTick();
            _motionWatcher.SyncTargets(_renderer.LastWindows);
            UpdateIcon();
            SyncTimerInterval();
        }
        finally { _rendering = false; }
    }

    void SyncTimerInterval()
    {
        int nextMs = _renderer.RecommendedIntervalMs;
        if (_timer.Interval != nextMs) _timer.Interval = nextMs;
    }

    void BoostMotion(bool renderNow)
    {
        if (_mgr.Paused) return;
        _renderer.NotifyMotion();
        SyncTimerInterval();
        if (!renderNow || _rendering) return;
        double elapsedMs = (_lastRenderStamp == 0)
            ? double.MaxValue
            : (Stopwatch.GetTimestamp() - _lastRenderStamp) * 1000.0 / Stopwatch.Frequency;
        if (elapsedMs >= 12.0)
        {
            try { RenderFrame(); }
            catch (Exception ex) { Log.Error("快速跟随刷新异常", ex); }
        }
    }

    void StartHook()
    {
        _hook = InputHook.For(_mgr);
        _mgr.RemoteScanWanted = _observer.Kick;
        _hook.IsWatchedRoot = h => _motionWatcher.IsWatchedRoot(h);
        _hook.WindowTouch = () => Post(() => BoostMotion(renderNow: true));
        _hook.Start();
    }

    void WaitQuitSignal()
    {
        using var quit = new EventWaitHandle(false, EventResetMode.ManualReset, QuitEventName);
        quit.WaitOne();
        Post(Quit);
    }

    ContextMenuStrip BuildMenu()
    {
        var m = new ContextMenuStrip();
        var title = new ToolStripMenuItem($"模拟器管家（EmuWarden v{Application.ProductVersion}，网关 :{(_cfg.EnableGateway ? _cfg.GatewayPort : 0)}）") { Enabled = false };

        var devicesMenu = new ToolStripMenuItem("当前设备与强释");
        devicesMenu.DropDownItems.Add("（暂无）");
        devicesMenu.DropDownOpening += (_, _) => PopulateDevicesMenu(devicesMenu);

        var recentMenu = new ToolStripMenuItem("最近网关记录");
        recentMenu.DropDownItems.Add("（暂无）");
        recentMenu.DropDownOpening += (_, _) =>
        {
            recentMenu.DropDownItems.Clear();
            var list = _mgr.RecentEvents;
            if (list.Count == 0)
            {
                recentMenu.DropDownItems.Add(new ToolStripMenuItem("（暂无）") { Enabled = false });
                return;
            }
            foreach (var ev in list)
                recentMenu.DropDownItems.Add(new ToolStripMenuItem($"{ev.At:HH:mm:ss}  {ev.Who} → {ev.Device}  {ev.Action}（{ev.Decision}）") { Enabled = false });
        };

        var logs = new ToolStripMenuItem("打开今天日志", null, (_, _) =>
        {
            string today = Path.Combine(Log.Dir, $"{DateTime.Now:yyyy-MM-dd}.log");
            if (File.Exists(today)) Process.Start(new ProcessStartInfo("notepad.exe", $"\"{today}\"") { UseShellExecute = true });
            else Process.Start(new ProcessStartInfo("explorer.exe", $"\"{Log.Dir}\"") { UseShellExecute = true });
        });

        var cancelClose = new ToolStripMenuItem("这次先别自动关", null, (_, _) =>
        {
            int n = _mgr.CancelAllAutoClose();
            _tray.ShowBalloonTip(2000, "模拟器管家（EmuWarden）", n > 0 ? $"已取消 {n} 台模拟器的自动关机" : "暂无设备正在倒计时关机", ToolTipIcon.Info);
        });

        var autoClose = new ToolStripMenuItem("空闲 5 分钟自动关模拟器") { CheckOnClick = true, Checked = _cfg.AutoClose };
        autoClose.CheckedChanged += (_, _) => { _cfg.AutoClose = autoClose.Checked; _cfg.Save(); };

        var pause = new ToolStripMenuItem("暂停门禁与提示") { CheckOnClick = true };
        pause.CheckedChanged += (_, _) =>
        {
            _mgr.Paused = pause.Checked;
            if (pause.Checked) _mgr.ClearVisuals();
            _iconKey = int.MinValue;
        };

        var autoStart = new ToolStripMenuItem("开机自动启动") { CheckOnClick = true, Checked = AutoStart };
        autoStart.CheckedChanged += (_, _) => AutoStart = autoStart.Checked;

        var quit = new ToolStripMenuItem("退出", null, (_, _) => Quit());

        m.Items.AddRange(new ToolStripItem[]
        {
            title, new ToolStripSeparator(),
            devicesMenu, recentMenu, logs, cancelClose,
            new ToolStripSeparator(),
            autoClose, pause, autoStart,
            new ToolStripSeparator(),
            quit,
        });
        m.Opening += (_, _) => autoStart.Checked = AutoStart;
        return m;
    }

    void PopulateDevicesMenu(ToolStripMenuItem menu)
    {
        menu.DropDownItems.Clear();
        var snaps = _mgr.SnapshotForUi();
        if (snaps.Count == 0)
        {
            menu.DropDownItems.Add(new ToolStripMenuItem("（当前无运行中的模拟器）") { Enabled = false });
            return;
        }
        foreach (var s in snaps)
        {
            var d = s.State;
            string who = d.HumanHold ? "持续接管中"
                : d.Foreground != null ? $"{d.Foreground.Identity?.FormatWho()} 占用中"
                : s.LiveReaders.Count > 0 ? $"{s.LiveReaders.Count} 个后台只读"
                : "空闲";
            var sub = new ToolStripMenuItem($"{d.DisplayName} ({d.DeviceKey}) — {who}");
            sub.DropDownItems.Add(new ToolStripMenuItem(d.HumanHold ? "还给 AI" : "持续接管", null, (_, _) => _mgr.ToggleHumanHold(d.DeviceKey)));
            sub.DropDownItems.Add(new ToolStripMenuItem("强制释放当前占用", null, (_, _) => ConfirmDeviceAction(d.DeviceKey, shutdown: false)));
            sub.DropDownItems.Add(new ToolStripMenuItem("安全关机", null, (_, _) => ConfirmDeviceAction(d.DeviceKey, shutdown: true)));
            menu.DropDownItems.Add(sub);
        }
    }

    readonly HashSet<string> _confirming = new();

    void ConfirmDeviceAction(string key, bool shutdown)
    {
        lock (_confirming)
            if (!_confirming.Add(key)) return;
        var stop = _stop.Token;
        // 独立消息循环，托盘和气泡仍可操作。同一台共用一个确认名额。
        var thread = new Thread(() =>
        {
            try
            {
                ConfirmAndRun(_mgr, key, shutdown, page =>
                    TaskDialog.ShowDialog(page) == page.Buttons[0], stop);
            }
            catch (Exception ex)
            {
                Log.Line($"托盘操作 {key} 失败：{ex.Message}");
            }
            finally
            {
                lock (_confirming) _confirming.Remove(key);
            }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    internal static void ConfirmAndRun(DeviceManager manager, string key, bool shutdown,
        Func<TaskDialogPage, bool> confirm, CancellationToken stop = default)
    {
        var snapshot = manager.SnapshotForUi().FirstOrDefault(s => s.State.DeviceKey == key);
        if (snapshot == null || !confirm(Confirmation(snapshot, shutdown))) return;
        if (stop.IsCancellationRequested || !manager.IsRunning(key)) return;

        if (shutdown) manager.Power(key, "stop", null, false);
        else manager.ForceRelease(key);
    }

    internal static TaskDialogPage Confirmation(DeviceSnapshot snapshot, bool shutdown)
    {
        var state = snapshot.State;
        var users = new List<string>();
        if (state.HumanHold || snapshot.HumanPauseSeconds > 0) users.Add("你");
        if (state.Foreground is { } holder)
            users.Add(holder.Identity?.FormatWho() ?? holder.Label ?? "前台任务");
        users.AddRange(snapshot.LiveReaders.Select(r => r.Identity?.FormatWho() ?? "只读任务"));

        string action = shutdown ? "关机" : "强制释放";
        string text = $"{state.DisplayName} ({state.DeviceKey})";
        if (users.Count > 0) text += $"\n正在使用：{string.Join("、", users.Distinct())}";
        if (shutdown)
        {
            text += "\n将关闭这台模拟器。";
            if (users.Count > 0) text += "正在使用的任务将中断。";
        }
        else
        {
            text += "\n";
            if (state.Foreground != null || snapshot.LiveReaders.Count > 0)
                text += "将中断正在使用这台模拟器的任务。";
            if (state.HumanHold) text += "将解除持续接管。";
            else if (snapshot.HumanPauseSeconds > 0) text += "将解除人工暂停。";
            if (users.Count == 0) text += "当前无人使用。";
        }

        var cancel = new TaskDialogButton("取消");
        return new TaskDialogPage
        {
            Caption = "模拟器管家",
            Heading = action,
            Text = text,
            Buttons = { new TaskDialogButton(action), cancel },
            DefaultButton = cancel,
            AllowCancel = true,
        };
    }

    static bool AutoStart
    {
        get
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey);
            return k?.GetValue(RunName) is string s && s.Contains(Environment.ProcessPath ?? "?", StringComparison.OrdinalIgnoreCase);
        }
        set
        {
            // 隔离实例不碰真实的开机自启
            if (AppPaths.Current.Instance != null) return;
            using var k = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) k.SetValue(RunName, $"\"{Environment.ProcessPath}\"");
            else k.DeleteValue(RunName, false);
        }
    }

    void UpdateIcon()
    {
        Color? c = _mgr.Paused ? Color.Silver : _renderer.TrayActiveColor;
        int key = _mgr.Paused ? 1 : c?.ToArgb() ?? 0;
        if (key == _iconKey) return;
        _iconKey = key;
        _tray.Icon = IconFor(_mgr.Paused ? null : c, _mgr.Paused);
        var events = _mgr.RecentEvents;
        string tip = _mgr.Paused ? "模拟器管家（已暂停）"
            : !_gateway.IsListening && _cfg.EnableGateway ? $"模拟器管家（网关未监听：{_gateway.LastError}）"
            : events.Count > 0 ? $"模拟器管家 · 网关 :{ _cfg.GatewayPort }\n{events[0].Who} → {events[0].Device} {events[0].Action}"
            : $"模拟器管家（EmuWarden）· 网关 :{ _cfg.GatewayPort }";
        _tray.Text = tip.Length > 127 ? tip[..126] + "…" : tip;
    }

    static readonly Lazy<Bitmap> BaseTrayBitmap = new(() =>
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("EmuWarden.tray-base.png");
        if (stream == null) return null;
        using var img = Image.FromStream(stream);
        return new Bitmap(img);
    });

    Icon IconFor(Color? active, bool paused = false)
    {
        int key = paused ? 1 : active?.ToArgb() ?? 0;
        if (_icons.TryGetValue(key, out var ic)) return ic;

        int sz = Math.Max(32, SystemInformation.SmallIconSize.Width);
        using var bmp = new Bitmap(sz, sz, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.CompositingQuality = CompositingQuality.HighQuality;
            g.Clear(Color.Transparent);

            var baseBmp = BaseTrayBitmap.Value;
            if (baseBmp != null)
            {
                if (paused)
                {
                    using var ia = new ImageAttributes();
                    ia.SetColorMatrix(new ColorMatrix(new[]
                    {
                        new[] { 0.27f, 0.27f, 0.27f, 0f, 0f },
                        new[] { 0.50f, 0.50f, 0.50f, 0f, 0f },
                        new[] { 0.11f, 0.11f, 0.11f, 0f, 0f },
                        new[] { 0f,    0f,    0f,    1f, 0f },
                        new[] { 0f,    0f,    0f,    0f, 1f },
                    }));
                    g.DrawImage(baseBmp, new Rectangle(0, 0, sz, sz), 0, 0, baseBmp.Width, baseBmp.Height, GraphicsUnit.Pixel, ia);

                    float r = sz * 0.22f;
                    float cx = sz * 0.76f;
                    float cy = sz * 0.76f;
                    using var bg = new SolidBrush(Color.FromArgb(245, 45, 48, 54));
                    g.FillEllipse(bg, cx - r, cy - r, r * 2, r * 2);
                    float bw = Math.Max(1.6f, r * 0.28f);
                    float bh = r * 0.85f;
                    float gap = r * 0.22f;
                    using var fg = new SolidBrush(Color.FromArgb(240, 240, 245));
                    g.FillRectangle(fg, cx - gap - bw, cy - bh / 2f, bw, bh);
                    g.FillRectangle(fg, cx + gap, cy - bh / 2f, bw, bh);
                }
                else
                {
                    g.DrawImage(baseBmp, new Rectangle(0, 0, sz, sz));
                    if (active is Color c)
                    {
                        float r = sz * 0.19f;
                        float ring = Math.Max(1.2f, sz * 0.055f);
                        float cx = sz * 0.78f;
                        float cy = sz * 0.78f;
                        using var outer = new SolidBrush(Color.FromArgb(238, 20, 22, 28));
                        g.FillEllipse(outer, cx - r - ring, cy - r - ring, (r + ring) * 2, (r + ring) * 2);
                        using var fill = new SolidBrush(c);
                        g.FillEllipse(fill, cx - r, cy - r, r * 2, r * 2);
                    }
                }
            }
            else if (active is Color c)
            {
                using var glow = new SolidBrush(Color.FromArgb(90, c));
                g.FillEllipse(glow, 1, 1, sz - 2, sz - 2);
                using var fill = new SolidBrush(c);
                g.FillEllipse(fill, sz * 0.19f, sz * 0.19f, sz * 0.62f, sz * 0.62f);
            }
            else
            {
                var col = paused ? Color.FromArgb(150, 150, 150) : Color.FromArgb(255, 160, 90);
                using var pen = new Pen(col, 4f);
                g.DrawEllipse(pen, 5, 5, sz - 10, sz - 10);
            }
        }
        ic = Icon.FromHandle(bmp.GetHicon());
        _icons[key] = ic;
        return ic;
    }

    void Quit()
    {
        _timer.Stop();
        _stop.Cancel();
        _web?.Dispose();
        if (_web != null) ConsolePlugin.Detach(AppPaths.Current.DataDir);
        _motionWatcher.Dispose();
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.TimeChanged -= OnTimeChanged;
        _mgr.SaveState();
        _bypass?.Dispose();
        _mgr.Audit.Stopped(DateTime.Now);
        _mgr.ClearVisuals();
        _observer.Dispose();
        _gateway.Dispose();
        _tray.Visible = false;
        _tray.Dispose();
        Log.Line("—— 退出 ——");
        ExitThread();
        Environment.Exit(0);
    }
}
