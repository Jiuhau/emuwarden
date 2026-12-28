using System.Diagnostics;
using System.Text;

namespace EmuWarden;

/// <summary>取帧工作进程给的一帧：自下而上的 BGR 像素。</summary>
sealed record LdFrame(int Width, int Height, byte[] Bgr);

/// <summary>工作进程的收发口。正式的是一个子进程，测试换成假的。</summary>
interface IFrameWorker : IDisposable
{
    Stream Input { get; }
    Stream Output { get; }
    bool Alive { get; }
}

/// <summary>
/// 管住那个取帧工作进程（<see cref="LdFrameWorker"/>）：按需拉起、一次只发一条、超时就换一个、闲着就收掉。
/// 厂商 DLL 不进管家主进程，所以这里任何失败都只是「这次拿不到帧」，由调用方转回真 adb。
/// </summary>
sealed class LdFrames : IDisposable
{
    internal const string DllName = "ldopengl64.dll";

    readonly SemaphoreSlim _one = new(1, 1);
    readonly string _ldDir;
    IFrameWorker _worker;
    DateTime _lastUse = DateTime.MinValue;
    System.Threading.Timer _idle;
    bool _disposed;

    /// <summary>测试替换：怎么起一个工作进程。</summary>
    internal Func<IFrameWorker> StartWorker;
    internal Func<DateTime> Now = () => DateTime.Now;
    internal TimeSpan IdleExit = TimeSpan.FromMinutes(5);
    internal TimeSpan Timeout = TimeSpan.FromSeconds(4);

    /// <summary>统计：成功取了几帧、工作进程重起过几次。只给日志和测试看。</summary>
    internal long Frames, Restarts;

    public LdFrames(string ldPlayerDir)
    {
        _ldDir = ldPlayerDir;
        StartWorker = SpawnChild;
    }

    /// <summary>雷电目录里有没有那个 DLL。没有就一直走真 adb。</summary>
    public bool Available => !string.IsNullOrEmpty(_ldDir) && File.Exists(Path.Combine(_ldDir, DllName));

    /// <summary>取一帧。拿不到就抛，调用方照常转发给真 adb。</summary>
    public async Task<LdFrame> CaptureAsync(int index, int pid, int width, int height, CancellationToken ct)
    {
        if (!Available) throw new InvalidOperationException("雷电目录里没有 " + DllName);
        if (!LdFrameWorker.Fits(width, height)) throw new ArgumentException("画面尺寸超出范围");
        await _one.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                var worker = Ensure();
                try
                {
                    var frame = await AskAsync(worker, index, pid, width, height, ct).ConfigureAwait(false);
                    _lastUse = Now();
                    Interlocked.Increment(ref Frames);
                    return frame;
                }
                catch (LdFrameRefused) { throw; }           // 工作进程好好地说了「这次不行」，不用重起
                catch (Exception) when (attempt == 0 && !ct.IsCancellationRequested)
                {
                    Recycle("没有按约定回话");                // 崩了、超时、回话读不懂：换一个再试一次
                }
            }
            throw new InvalidOperationException("取帧工作进程连着两次没给出结果");
        }
        finally { _one.Release(); }
    }

    async Task<LdFrame> AskAsync(IFrameWorker worker, int index, int pid, int width, int height, CancellationToken ct)
    {
        byte[] request = Encoding.ASCII.GetBytes($"{index} {pid} {width} {height}\n");
        await worker.Input.WriteAsync(request, ct).ConfigureAwait(false);
        await worker.Input.FlushAsync(ct).ConfigureAwait(false);

        var head = new byte[6];
        await ReadExactAsync(worker.Output, head, 6, ct).ConfigureAwait(false);
        int length = BitConverter.ToInt32(head, 2);
        if (length < 0 || length > 256 * 1024 * 1024) throw new InvalidDataException("回话长度无效");
        var body = new byte[length];
        await ReadExactAsync(worker.Output, body, length, ct).ConfigureAwait(false);

        string tag = Encoding.ASCII.GetString(head, 0, 2);
        if (tag == "ER") throw new LdFrameRefused(Encoding.UTF8.GetString(body));
        if (tag != "OK" || length != width * height * 3) throw new InvalidDataException("回话不是一帧完整画面");
        return new LdFrame(width, height, body);
    }

    async Task ReadExactAsync(Stream from, byte[] into, int count, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Timeout);
        // 管道上的异步读不一定理会取消信号：到时间直接收掉工作进程，读自然就断了
        using var _ = limit.Token.Register(() => Recycle("超时"));
        int got = 0;
        while (got < count)
        {
            int n;
            try { n = await from.ReadAsync(into.AsMemory(got, count - got), limit.Token).ConfigureAwait(false); }
            // 自己设的时限到了，不是调用方取消：换成普通失败往上抛，免得被当成「这条连接取消了」而漏掉转回真 adb
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException("取帧工作进程超时没有回话"); }
            if (n <= 0) throw new EndOfStreamException("取帧工作进程提前断开");
            got += n;
        }
    }

    IFrameWorker Ensure()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(LdFrames));
        if (_worker is { Alive: true }) return _worker;
        _worker?.Dispose();
        _worker = StartWorker() ?? throw new InvalidOperationException("起不了取帧工作进程");
        _idle ??= new System.Threading.Timer(_ => SweepIdle(), null, 60_000, 60_000);
        return _worker;
    }

    void Recycle(string why)
    {
        var worker = Interlocked.Exchange(ref _worker, null);
        if (worker == null) return;
        Interlocked.Increment(ref Restarts);
        Log.Line($"雷电取帧工作进程{why}，已收掉重起");
        try { worker.Dispose(); } catch { }
    }

    /// <summary>闲着就把工作进程收了：不占住已经关机的模拟器，也不白占内存。</summary>
    internal void SweepIdle()
    {
        if (_worker == null || Now() - _lastUse < IdleExit) return;
        if (!_one.Wait(0)) return;
        try
        {
            if (_worker != null && Now() - _lastUse >= IdleExit)
            {
                var worker = Interlocked.Exchange(ref _worker, null);
                try { worker?.Dispose(); } catch { }
            }
        }
        finally { _one.Release(); }
    }

    IFrameWorker SpawnChild()
    {
        string exe = Environment.ProcessPath ?? throw new InvalidOperationException("找不到管家自己的程序路径");
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add(LdFrameWorker.Flag);
        psi.ArgumentList.Add(_ldDir);
        return new ChildWorker(Process.Start(psi));
    }

    public void Dispose()
    {
        _disposed = true;
        _idle?.Dispose();
        var worker = Interlocked.Exchange(ref _worker, null);
        try { worker?.Dispose(); } catch { }
    }

    /// <summary>真的子进程。父进程一没，它的标准输入就断，自己跟着退出。</summary>
    sealed class ChildWorker : IFrameWorker
    {
        readonly Process _p;
        public ChildWorker(Process p)
        {
            _p = p ?? throw new InvalidOperationException("取帧工作进程没有起来");
            _ = p.StandardError.ReadToEndAsync();   // 不读会把管道堵死
        }
        public Stream Input => _p.StandardInput.BaseStream;
        public Stream Output => _p.StandardOutput.BaseStream;
        public bool Alive { get { try { return !_p.HasExited; } catch { return false; } } }
        public void Dispose()
        {
            try { if (!_p.HasExited) _p.Kill(entireProcessTree: true); } catch { }
            try { _p.Dispose(); } catch { }
        }
    }
}

/// <summary>工作进程明确回了「这次取不到」：是预期之内的失败，不重起进程。</summary>
sealed class LdFrameRefused(string message) : InvalidOperationException(message);
