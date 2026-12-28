using System.Runtime.InteropServices;
using static EmuWarden.Native;

namespace EmuWarden;

/// <summary>
/// 低级鼠标/键盘钩子，分两路：
///   Injected：程序模拟出来的（带 INJECTED 标记）点击和按键——远程软件、桌面工具；
///   Real：本机真鼠标真键盘的点击、滚轮、按键。
/// 两路用同一套规则，这些不算：鼠标移动；把窗口点到前台的那一下（点之前前台不是这个窗口）；
/// Alt/Win 组合键（Alt+Tab、Win+D 切窗口）、单按修饰键、别的程序登记的全局快捷键（截图之类）和 PrtSc；
/// 按住期间窗口挪动或改了大小（在拖窗口）。输入法发的字单独报，远程打字会走这条。
/// 是不是点在模拟器画面里、模拟输入算谁的，交给 DeviceManager 判断。
/// </summary>
sealed class InputHook
{
    public Action<IntPtr, POINT, bool> Injected;   // (窗口, 鼠标位置, 是不是键盘)，在钩子线程上调用
    public Action<IntPtr, POINT, bool> Real;       // 同上
    public Action<IntPtr> InjectedText;            // 以输入法方式发来的字（VK_PACKET），参数是前台窗口
    public Func<IntPtr, bool> IsWatchedRoot;   // 判断根窗口是否为已跟踪的模拟器窗口（钩子线程无锁只读）
    public Action WindowTouch;                 // 真鼠标按住/松开模拟器窗口（含标题栏拖动与激活），用于立刻切高频跟随

    /// <summary>(修饰键, 按键) 是不是已被别的程序登记为全局快捷键。修饰键用 MOD_*。</summary>
    public Func<uint, uint, bool> HotkeyTaken = RegisteredElsewhere;

    internal const uint MOD_ALT = 1, MOD_CONTROL = 2, MOD_SHIFT = 4;
    const uint MOD_NOREPEAT = 0x4000;
    const int ProbeHotkeyId = 0x6D47, ERROR_HOTKEY_ALREADY_REGISTERED = 1409;

    /// <summary>哪个钩子（鼠标 / 键盘）被系统摘掉过、从什么时候起没收到输入。已经重新装上了。在钩子线程上调用。</summary>
    public Action<string, DateTime> Revived;

    readonly HookGuard _mouse, _keyboard;
    Press? _press, _injectedPress;   // 分开记：远程和本机可能同时按着
    bool _dragWatch;

    /// <summary>按住中的左键；Frame 是按下时根窗口的位置大小。</summary>
    readonly record struct Press(IntPtr Window, POINT Point, (int, int, int, int) Frame);

    public InputHook()
    {
        _mouse = new(WH_MOUSE_LL, OnMouse) { Revived = since => Revived?.Invoke("鼠标", since) };
        _keyboard = new(WH_KEYBOARD_LL, OnKey) { Revived = since => Revived?.Invoke("键盘", since) };
    }

    /// <summary>接到管家上。回调里只排队，不碰管家的锁：等久了钩子会被系统摘掉。</summary>
    public static InputHook For(DeviceManager mgr)
    {
        var inbox = new HookInbox();
        return new InputHook
        {
            Real = (h, pt, kb) => inbox.Post(() => mgr.OnHumanInput(h, pt, kb)),
            // 模拟输入可能很密，不和真鼠标真键盘排一个队
            Injected = (h, pt, kb) => Aside(() => mgr.OnInjectedInput(h, pt, kb)),
            InjectedText = h => Aside(() => mgr.OnInjectedText(h)),
            Revived = (which, since) => inbox.Post(() => mgr.NoteHookRevived(which, since)),
        };

        static void Aside(Action work) => Task.Run(() =>
        {
            try { work(); }
            catch (Exception e) { Log.Error("处理模拟输入出错", e); }
        });
    }

    [StructLayout(LayoutKind.Sequential)] struct LastInput { public int Size; public uint Time; }
    [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LastInput info);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT pt);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
    [DllImport("user32.dll", SetLastError = true)] static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hwnd, int id);

    public void Start()
    {
        var t = new Thread(Run) { IsBackground = true, Name = "input-hook" };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
    }

    void Run()
    {
        if (!_mouse.Start() | !_keyboard.Start()) Log.Line("[出错] 装鼠标/键盘钩子失败，错误码 " + Marshal.GetLastWin32Error());
        var check = new HookCheck(_mouse, _keyboard);
        // A long press or drag is still human input even without new down events.
        using var timer = new System.Windows.Forms.Timer { Interval=500 };
        timer.Tick += (_,_) =>
        {
            bool lmbDown = GetAsyncKeyState(1) < 0;
            if (_dragWatch)
            {
                if (!lmbDown) _dragWatch = false;
                WindowTouch?.Invoke();
            }
            HeldTick(lmbDown, injected: false);
            HeldTick(lmbDown, injected: true);
            var last = new LastInput { Size = Marshal.SizeOf<LastInput>() };
            if (GetLastInputInfo(ref last) && GetCursorPos(out var cursor)) check.Tick(last.Time, cursor);
        };
        timer.Start();
        Application.Run();
    }

    /// <summary>左键按住期间定时重报一次按下的位置。</summary>
    internal void HeldTick(bool lmbDown, bool injected)
    {
        ref var press = ref injected ? ref _injectedPress : ref _press;
        if (press is not { } p) return;
        // 窗口挪了或改了大小：这是在拖窗口，按下时的屏幕坐标也不再指着原来的地方
        bool moved = FrameOf(p.Window) != p.Frame;
        if (moved || !lmbDown) press = null;
        if (moved) return;
        (injected ? Injected : Real)?.Invoke(p.Window, p.Point, false);
    }

    /// <summary>一次按下或滚轮（under 是鼠标下面的窗口）。</summary>
    internal void Down(int msg, IntPtr under, POINT pt, IntPtr foreground, bool injected)
    {
        var report = injected ? Injected : Real;
        if (report == null) return;
        bool wheel = msg is 0x20A or 0x20E;
        if (!wheel && Activates(under, foreground)) return;
        if (msg == 0x201)
        {
            var press = new Press(under, pt, FrameOf(under));
            if (injected) _injectedPress = press;
            else _press = press;
        }
        report(under, pt, false);
    }

    /// <summary>左键松开：按住过的话再报一次，长按和拖动结束时重新起算。</summary>
    internal void Up(bool injected) => HeldTick(false, injected);

    static (int, int, int, int) FrameOf(IntPtr under)
    {
        IntPtr root = GetAncestor(under, GA_ROOT);
        return root != IntPtr.Zero && GetWindowRect(root, out var r) ? (r.Left, r.Top, r.Right, r.Bottom) : default;
    }

    /// <summary>一次按键按下。modifiers 是此刻按着的 Ctrl/Alt/Shift（MOD_*）。</summary>
    internal void Key(int msg, uint vk, bool winHeld, IntPtr foreground, bool injected, uint modifiers = 0)
    {
        if (injected && msg == 0x100 && vk == 0xE7) InjectedText?.Invoke(foreground);
        else if (CountsAsTyping(msg, vk, winHeld) && !IsGlobalHotkey(vk, modifiers, foreground))
            (injected ? Injected : Real)?.Invoke(foreground, default, true);
    }

    /// <summary>这一下是按给别的程序的（全局快捷键、截屏键），不是在模拟器里打字。</summary>
    bool IsGlobalHotkey(uint vk, uint modifiers, IntPtr foreground)
    {
        if (vk == 0x2C) return true;   // PrtSc
        // 不带 Ctrl/Alt 的字母和数字（含小键盘）是正常打字，不查
        if ((modifiers & (MOD_CONTROL | MOD_ALT)) == 0 && vk is >= 0x30 and <= 0x39 or >= 0x41 and <= 0x5A or >= 0x60 and <= 0x69)
            return false;
        // 前台不是模拟器时反正不算数，别白查
        if (IsWatchedRoot != null && !IsWatchedRoot(GetAncestor(foreground, GA_ROOT))) return false;
        return HotkeyTaken(modifiers, vk);
    }

    /// <summary>试着登记一下：被占用会失败；登记成了立刻还回去。在键盘钩子里调用，不能慢。</summary>
    static bool RegisteredElsewhere(uint modifiers, uint vk)
    {
        if (!RegisterHotKey(IntPtr.Zero, ProbeHotkeyId, modifiers | MOD_NOREPEAT, vk))
            return Marshal.GetLastWin32Error() == ERROR_HOTKEY_ALREADY_REGISTERED;
        UnregisterHotKey(IntPtr.Zero, ProbeHotkeyId);
        return false;
    }

    /// <summary>这一下鼠标按下会把别的窗口点到前台（点之前前台不是它）：只是切过去看，不算动手。</summary>
    internal static bool Activates(IntPtr under, IntPtr foreground) =>
        under != IntPtr.Zero && GetAncestor(under, GA_ROOT) != GetAncestor(foreground, GA_ROOT);

    /// <summary>这一下算不算在模拟器里打字：Alt/Win 组合（切窗口）、单按修饰键和输入法发的字（VK_PACKET 0xE7）不算。</summary>
    internal static bool CountsAsTyping(int msg, uint vk, bool winHeld) =>
        msg == 0x100 && !winHeld && vk is not (0xE7 or 0x10 or 0x11 or 0x12 or >= 0xA0 and <= 0xA5 or 0x5B or 0x5C);

    void OnMouse(int code, IntPtr w, IntPtr l)
    {
        if (code >= 0)
        {
            int msg = (int)w;
            // 左/右/中键按下、滚轮、侧键
            if (msg is 0x201 or 0x202 or 0x204 or 0x207 or 0x20A or 0x20B or 0x20E)
            {
                var s = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(l);
                bool injected = (s.flags & 1) != 0;   // LLMHF_INJECTED
                if (msg==0x202)
                {
                    if (!injected && _dragWatch)
                    {
                        _dragWatch = false;
                        WindowTouch?.Invoke();
                    }
                    Up(injected);
                }
                else
                {
                    IntPtr h = WindowFromPoint(s.pt);
                    if (!injected && msg == 0x201 && WindowTouch != null && IsWatchedRoot != null && h != IntPtr.Zero)
                    {
                        IntPtr root = GetAncestor(h, GA_ROOT);
                        if (root != IntPtr.Zero && IsWatchedRoot(root))
                        {
                            _dragWatch = true;
                            WindowTouch();
                        }
                    }
                    Down(msg, h, s.pt, GetForegroundWindow(), injected);
                }
            }
        }
    }

    void OnKey(int code, IntPtr w, IntPtr l)
    {
        if (code >= 0 && ((int)w == 0x100 || (int)w == 0x104))
        {
            var s = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(l);
            bool winHeld = GetAsyncKeyState(0x5B) < 0 || GetAsyncKeyState(0x5C) < 0;
            uint modifiers = (GetAsyncKeyState(0x12) < 0 ? MOD_ALT : 0) | (GetAsyncKeyState(0x11) < 0 ? MOD_CONTROL : 0) |
                             (GetAsyncKeyState(0x10) < 0 ? MOD_SHIFT : 0);
            Key((int)w, s.vkCode, winHeld, GetForegroundWindow(), (s.flags & 0x10) != 0, modifiers);   // LLKHF_INJECTED
        }
    }
}
