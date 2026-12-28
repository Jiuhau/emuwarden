using System.Collections.Concurrent;
using static EmuWarden.Native;

namespace EmuWarden;

/// <summary>
/// 看着一个低级钩子（鼠标或键盘）。回调慢过系统时限，系统会悄悄摘掉它，而且没有办法直接问还在不在。
/// 所以发现「有输入、钩子却没收到」时再装一个备用的：后装的先收到，它往下传完，原来那个没跟着收到，
/// 就是真被摘了，备用的顶上并报一声；跟着收到了就是虚惊，备用的撤掉。
/// 前台是管理员程序时两个都收不到，那就一直等着，不算被摘。只在钩子线程上用。
/// </summary>
sealed class HookGuard
{
    const int SpareRetryMs = 30_000;

    sealed class Link
    {
        public HookProc Proc;   // 要一直留着引用，被回收了系统回调就会出错
        public IntPtr Handle;
    }

    readonly Action<int, IntPtr, IntPtr> _handle;
    Link _main, _spare;
    bool _mainSaw;
    long _spareAt;

    internal Func<HookProc, IntPtr> Install;
    internal Action<IntPtr> Remove = h => UnhookWindowsHookEx(h);
    internal Func<int, IntPtr, IntPtr, IntPtr> Next = (code, w, l) => CallNextHookEx(IntPtr.Zero, code, w, l);
    /// <summary>确认原来的被摘、备用的已经顶上。参数是原来那个最后一次收到输入的时间。</summary>
    internal Action<DateTime> Revived;

    /// <summary>最后一次收到输入（开机以来的毫秒）。</summary>
    public long SeenAt { get; private set; } = Environment.TickCount64;
    DateTime _seenAt = DateTime.Now;

    public HookGuard(int kind, Action<int, IntPtr, IntPtr> handle)
    {
        _handle = handle;
        Install = proc => SetWindowsHookEx(kind, proc, GetModuleHandle(null), 0);
    }

    public bool Start() => (_main = Add()).Handle != IntPtr.Zero;

    /// <summary>有输入却没收到：装个备用的，等下一次输入来验。</summary>
    public void Doubt()
    {
        long now = Environment.TickCount64;
        if (_spare != null && now - _spareAt < SpareRetryMs) return;
        if (_spare != null) Remove(_spare.Handle);   // 备用的放久了自己也可能被摘，换一个
        _spareAt = now;
        _spare = Add();
        if (_spare.Handle == IntPtr.Zero) _spare = null;
    }

    Link Add()
    {
        var link = new Link();
        link.Proc = (code, w, l) => On(link, code, w, l);
        link.Handle = Install(link.Proc);
        return link;
    }

    IntPtr On(Link link, int code, IntPtr w, IntPtr l)
    {
        if (link != _spare)
        {
            _mainSaw = true;
            Take(code, w, l);
            return Next(code, w, l);
        }
        _mainSaw = false;
        IntPtr result = Next(code, w, l);
        if (link != _spare) return result;
        if (!_mainSaw && result != IntPtr.Zero) return result;   // 半路被别的程序的钩子吞了，说明不了什么，等下一次
        if (_mainSaw) Remove(_spare.Handle);
        else
        {
            var lastSeen = _seenAt;
            Remove(_main.Handle);
            _main = _spare;
            Take(code, w, l);
            Revived?.Invoke(lastSeen);
        }
        _spare = null;
        return result;
    }

    // 异常不能漏出系统回调，漏出去整个管家（连同 adb 网关）就退了
    void Take(int code, IntPtr w, IntPtr l)
    {
        SeenAt = Environment.TickCount64;
        _seenAt = DateTime.Now;
        try { _handle(code, w, l); }
        catch (Exception e) { Log.Error("输入钩子处理出错", e); }
    }
}

/// <summary>
/// 每隔一会儿对一次账：系统说有输入，两个钩子都没收到；或者光标动了，鼠标钩子没收到。
/// </summary>
sealed class HookCheck(HookGuard mouse, HookGuard keyboard)
{
    uint _input;
    POINT _cursor;
    long _at = -1;

    /// <param name="input">系统记的最后一次输入时间。</param>
    public void Tick(uint input, POINT cursor)
    {
        long since = _at;
        bool moved = cursor.X != _cursor.X || cursor.Y != _cursor.Y, any = input != _input || moved;
        (_input, _cursor, _at) = (input, cursor, Environment.TickCount64);
        if (since < 0 || !any) return;
        bool mouseSaw = mouse.SeenAt >= since, keyboardSaw = keyboard.SeenAt >= since;
        if (!mouseSaw && (moved || !keyboardSaw)) mouse.Doubt();
        if (!mouseSaw && !keyboardSaw) keyboard.Doubt();
    }
}

/// <summary>钩子收到的事交给另一个线程按先后处理：钩子回调里不能等锁、不能写盘。</summary>
sealed class HookInbox
{
    readonly BlockingCollection<Action> _work = new(1000);

    public HookInbox() => new Thread(() =>
    {
        foreach (var work in _work.GetConsumingEnumerable())
        {
            try { work(); }
            catch (Exception e) { Log.Error("处理输入出错", e); }
        }
    }) { IsBackground = true, Name = "input-inbox" }.Start();

    /// <summary>立即返回；积了一千件还没处理完就丢掉新的。</summary>
    public void Post(Action work) => _work.TryAdd(work);
}
